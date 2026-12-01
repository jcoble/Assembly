using Assembly.Application.Common.Database;
using Assembly.Engine.Board;
using Assembly.Engine.Contracts;

namespace Assembly.Engine;

public sealed partial class EngineCommands
{
    public CommandResult ApplyBoardChangeCard(IWriteScope scope, CommandContext context, ChangeBoardCard command) =>
        Apply(scope, context, command);

    public CommandResult ApplyBoardAddNote(IWriteScope scope, CommandContext context, AddBoardNote command) =>
        Apply(scope, context, command);
}
