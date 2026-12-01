using Assembly.Engine.Board;
using Assembly.Engine.Effects;
using Assembly.Engine.Workflows;
using Assembly.Application.Common.Engine;
using Assembly.Engine.Providers;
using Assembly.Engine.Recording;
using System.Text.Json;
using Assembly.Application.Common.Database;
using Assembly.Engine.Contracts;
using Assembly.Engine.Persistence;
using Assembly.Engine.Sessions;
using Assembly.Engine.Runs;
using Assembly.Engine.NeedsMe;
using Assembly.Engine.Messages;
using Assembly.Engine.Handoffs;
using Assembly.Engine.Prs;

namespace Assembly.Engine;

public sealed partial class EngineCommands
{
    private readonly string _machine;
    private readonly ISessionProjectProjection? _projectProjection;
    private readonly Func<string, string, bool>? _isConfiguredProvider;
    private readonly SessionLimits _limits;
    private readonly Func<int> _messageLimit;
    private readonly MessageExpiryPolicy _expiryPolicy;
    private readonly Action<IWriteScope, CommandContext, StartSession>? _projectStart;
    private readonly Func<string, string>? _accountContext;
    private readonly Func<string, string?>? _resolveVendorFamily;
    private readonly Func<IWriteScope, CommandContext, Effect, EffectReceipt, MessageDelivery?, MessageOutcome?>? _projectCompletion;

    public EngineCommands(string machine, SessionLimits limits, Func<int>? messageLimit = null,
        Action<IWriteScope, CommandContext, StartSession>? projectStart = null, Func<string, string>? accountContext = null,
        Func<IWriteScope, CommandContext, Effect, EffectReceipt, MessageDelivery?, MessageOutcome?>? projectCompletion = null, MessageExpiryPolicy? expiryPolicy = null,
        Func<string, string, bool>? isConfiguredProvider = null, ISessionProjectProjection? projectProjection = null,
        Func<string, string?>? resolveVendorFamily = null)
    {
        _machine = machine;
        _projectProjection = projectProjection;
        _isConfiguredProvider = isConfiguredProvider;
        _projectStart = projectStart;
        _accountContext = accountContext;
        _resolveVendorFamily = resolveVendorFamily;
        _projectCompletion = projectCompletion;
        _expiryPolicy = expiryPolicy ?? new();
        ArgumentNullException.ThrowIfNull(limits);
        _limits = limits;
        _messageLimit = messageLimit ?? (() => 20);
    }

    public CommandResult Apply(IWriteScope scope, CommandContext context, EngineCommand command, string? preparedError = null)
    {
        if (command is CompleteEffect { Receipt.WorkflowReceiptConfirmation: not null } completion)
            return ApplyPreparedReceiptCompletion(scope, context, completion);
        if (command is SendOwnerPrompt or RecordProviderCheck || command is WorkflowCommand and not (Workflows.Runs.PauseWorkflow or Workflows.Runs.ResumeWorkflow or Workflows.Runs.RetryWorkflowStep or Workflows.Runs.DecideWorkflowStep or Workflows.Runs.KeepWorkflowSucceeded or Workflows.Runs.UndoWorkflowKeep or Workflows.Runs.GrantWorkflowScope or Workflows.Runs.SetWorkflowMute))
            return new(false, false, "forbidden", context.ExpectedVersion, 0, context.Epoch);
        // Raw boundary arguments are transient: even the journal fingerprint and size check use structural previews.
        var canonical = RecordingTransitions.JournalJson(command);
        return EngineJournal.Execute(scope, context, canonical, () =>
        {
            if (context.Machine != _machine)
                return new(false, false, "wrong_machine", context.ExpectedVersion, 0, context.Epoch);
            // New operation phases require a scope-bound admission. Existing ordinary GUID receipts replay above.
            if (command is HandoffOutcome or AdoptSession)
                return new(false, false, "forbidden", context.ExpectedVersion, 0, context.Epoch);
            if (preparedError is not null)
                return new(false, false, preparedError, context.ExpectedVersion, 0, context.Epoch);
            return command switch
            {
                EffectCommand effect => EffectTransitions.Apply(scope, context, effect, _projectCompletion, _expiryPolicy, _projectProjection),
                SignInCommand signIn => SignInTransitions.Apply(scope, context, signIn, _isConfiguredProvider),
                ProviderCommand provider => ProviderTransitions.Apply(scope, context, provider, _isConfiguredProvider),
                RecordingCommand recording => RecordingTransitions.Apply(scope, context, recording),
                PrCommand pr => PrTransitions.Apply(scope, context, pr),
                HandoffCommand handoff => HandoffTransitions.Apply(scope, context, handoff),
                ReportSignInNeeded report => AuthTransitions.Report(scope, context, report, _isConfiguredProvider, _expiryPolicy),
                BlockSignInNeeded block => AuthTransitions.Block(scope, context, block, _isConfiguredProvider, _expiryPolicy),
                RecordAuthRetryStarted retry => AuthRetryStart.Apply(scope, context, retry, _isConfiguredProvider),
                MessageCommand message => MessageTransitions.Apply(scope, context, message, _messageLimit(), _expiryPolicy),
                NeedCommand need => NeedTransitions.Apply(scope, context, need, _expiryPolicy, _isConfiguredProvider),
                WorkflowCommand workflow => Workflows.Runs.WorkflowControlTransitions.Apply(scope, context, workflow),
                BoardCommand board => BoardTransitions.Apply(scope, context, board),
                RunCommand run => RunTransitions.Apply(scope, context, run),
                StepCommand step => StepTransitions.Apply(scope, context, step),
                SessionCommand session => ApplySession(scope, context, session),
                _ => new(false, false, "unsupported_command", context.ExpectedVersion, 0, context.Epoch)
            };
        });
    }

    public CommandResult ApplyOwnerPrompt(IWriteScope scope, CommandContext context, PreparedOwnerPrompt prepared)
    {
        var result = EngineJournal.Execute(scope, context, prepared.CanonicalJournal, () =>
        {
            if (context.Machine != _machine || prepared.Machine != _machine)
                return new(false, false, "wrong_machine", context.ExpectedVersion, 0, context.Epoch);
            if (context.Actor.Kind != ActorKind.Window || context.Actor.Id != "owner")
                return new(false, false, "forbidden", context.ExpectedVersion, 0, context.Epoch);
            if (context.ExpectedVersion != 0 || context.Epoch != 0 ||
                context.EntityId != OwnerPromptIdentity.MessageId(prepared.ToSessionId, prepared.ClientId) ||
                context.CommandId != OwnerPromptIdentity.CommandId(_machine, prepared.ToSessionId, prepared.ClientId))
                return new(false, false, "bad_args", context.ExpectedVersion, 0, context.Epoch);
            return MessageTransitions.ApplyOwnerPrompt(scope, context, prepared, _expiryPolicy);
        });
        return result.Error == "command_id_conflict" ? result with { Error = "client_id_conflict" } : result;
    }

    private CommandResult ApplySession(IWriteScope scope, CommandContext context, SessionCommand command, byte[]? titleUtf8 = null, PreparedStartEffectPayload? startEffectPayload = null,
        Action<IWriteScope, CommandContext, StartSession>? projectStart = null)
    {
        var depth = _limits.ReadDepth();
        var children = _limits.ReadChildren();
        var accountContext = command switch
        {
            StartSession start => _accountContext?.Invoke(start.Provider) ?? "",
            ImportProviderSession imported => _accountContext?.Invoke(imported.Provider) ?? "",
            _ => ""
        };
        var result = SessionTransitions.ApplyPreparedTitle(scope, context, command, depth, children, accountContext, titleUtf8, _expiryPolicy, startEffectPayload, _projectProjection);
        if (result.Applied && command is StartSession accepted)
            (projectStart ?? _projectStart)?.Invoke(scope, context, accepted);
        return result;
    }
}
