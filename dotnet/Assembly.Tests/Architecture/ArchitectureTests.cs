using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;

namespace Assembly.Tests.Architecture;

/// <summary>
/// The layout's rules (plan section 4): the core in layers, every other part one folder per feature. It reads the
/// built assemblies for what they reference and the retained .NET and native source trees for the rest.
/// </summary>
public sealed partial class ArchitectureTests
{
    /// <summary>
    /// The most files one folder may hold, counting the files directly in it. 30 is the plan's number, and it's Jesse's to
    /// change (plan section 12).
    /// </summary>
    private const int MaxFilesPerFolder = 30;

    private static readonly string Root = FindRoot();

    [Fact]
    public void Domain_references_no_other_assembly_of_ours()
    {
        Assert.Empty(OurReferences("Assembly.Domain"));
    }

    [Fact]
    public void Application_references_only_domain()
    {
        Assert.Equal(["Assembly.Domain"], OurReferences("Assembly.Application"));
    }

    [Theory]
    [InlineData("Assembly.Domain")]
    [InlineData("Assembly.Application")]
    [InlineData("Assembly.Engine")]
    public void The_core_uses_no_sqlite_web_server_or_process(string name)
    {
        var references = Load(name).GetReferencedAssemblies().Select(reference => reference.Name!).ToList();
        Assert.DoesNotContain(references, reference => reference.StartsWith("Microsoft.Data.Sqlite", StringComparison.Ordinal));
        Assert.DoesNotContain(references, reference => reference.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
        // Starting a process stays in Infrastructure: no type of System.Diagnostics.Process may be named at all.
        Assert.DoesNotContain(TypeReferences(name), type => type.StartsWith("System.Diagnostics.Process", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Assembly.Domain")]
    [InlineData("Assembly.Application")]
    [InlineData("Assembly.Engine")]
    public void The_core_opens_no_files(string name)
    {
        // Files on disk are an outside system: Infrastructure and the hosts open them and hand the core a stream or text.
        string[] banned = ["System.IO.File", "System.IO.Directory", "System.IO.FileStream", "System.IO.FileInfo", "System.IO.DirectoryInfo"];
        Assert.DoesNotContain(TypeReferences(name), banned.Contains);
        Assert.Empty(PathConstructors(name));
    }

    [Theory]
    [InlineData("Assembly.Domain")]
    [InlineData("Assembly.Application")]
    [InlineData("Assembly.Engine")]
    public void The_core_makes_no_native_calls(string name)
    {
        // Native calls go in Infrastructure. A LibraryImport's generated stub is a DllImport, so this catches both.
        using var stream = File.OpenRead(Load(name).Location);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var native = metadata.MethodDefinitions.Select(metadata.GetMethodDefinition)
            .Where(method => (method.Attributes & MethodAttributes.PinvokeImpl) != 0)
            .Select(method => $"{metadata.GetString(metadata.GetTypeDefinition(method.GetDeclaringType()).Name)}.{metadata.GetString(method.Name)}")
            .ToList();
        Assert.Empty(native);
    }

    [Fact]
    public void Engine_references_application_contracts_and_domain_proofs()
    {
        Assert.Equal(["Assembly.Application", "Assembly.Domain"], OurReferences("Assembly.Engine"));
    }

    [Fact]
    public void Infrastructure_references_no_host()
    {
        var references = OurReferences("Assembly.Infrastructure");
        Assert.DoesNotContain("Assembly.Desktop", references);
        Assert.DoesNotContain("Assembly.Remote", references);
    }

    [Theory]
    [InlineData("Assembly.Domain")]
    [InlineData("Assembly.Application")]
    [InlineData("Assembly.Engine")]
    [InlineData("Assembly.Infrastructure")]
    public void Every_file_s_namespace_matches_its_folder(string project)
    {
        var folder = Path.Combine(Root, "dotnet", project);
        var wrong = SourceFiles(folder)
            .Select(file => (file, expected: Expected(project, folder, file), found: NamespaceOf(file)))
            .Where(file => file.found != file.expected)
            .Select(file => $"{Relative(file.file)}: {file.found ?? "no namespace"}, not {file.expected}")
            .ToList();
        Assert.Empty(wrong);
    }

    [Fact]
    public void No_feature_names_another()
    {
        // A feature is a folder under Application/Features/. Its code there, and its outside systems in the
        // Infrastructure folder of the same name, never name another feature's namespace in either project.
        var features = Path.Combine(Root, "dotnet", "Assembly.Application", "Features");
        Assert.True(Directory.Exists(features), $"{Relative(features)} doesn't exist yet");
        var names = Directory.GetDirectories(features).Select(folder => Path.GetFileName(folder)!).ToList();
        var crossings = (
            from feature in names
            from folder in new[] { Path.Combine(features, feature), Path.Combine(Root, "dotnet", "Assembly.Infrastructure", feature) }
            where Directory.Exists(folder)
            from file in SourceFiles(folder)
            let text = File.ReadAllText(file)
            from other in names
            where other != feature
                  && Regex.IsMatch(text, $@"\bAssembly\.(Application\.Features|Infrastructure)\.{other}\b")
            select $"{Relative(file)} names {other}").ToList();
        Assert.Empty(crossings);
    }

    [Fact]
    public void No_folder_holds_more_than_the_limit()
    {
        Assert.Empty(FindCrowdedFolders(Root));
    }

    private static readonly string[] ProductionAssemblies =
        ["Assembly.Domain", "Assembly.Application", "Assembly.Engine", "Assembly.Infrastructure", "Assembly.Remote", "Assembly.Desktop"];

    private static readonly HashSet<string> SanctionedProviderFiles = new(StringComparer.Ordinal)
    {
        "dotnet/Assembly.Application/Common/Acp/ProviderGlyph.cs",
        "dotnet/Assembly.Application/Common/Agents/AccountContext.cs",
        "dotnet/Assembly.Infrastructure/Updates/CliCommand.cs",
        "dotnet/Assembly.Infrastructure/Updates/CliReleaseSource.cs",
        "dotnet/Assembly.Infrastructure/Updates/UpdateSource.cs",
        "dotnet/Assembly.Infrastructure/Usage/ProviderQuotaService.cs",
        "dotnet/Assembly.Infrastructure/Usage/ProviderQuotaService.OAuth.cs",
        "dotnet/Assembly.Infrastructure/Usage/UsageHistoryIndexer.cs",
        "dotnet/Assembly.Infrastructure/Usage/UsageHistoryStore.cs",
        "dotnet/Assembly.Infrastructure/Transcript/ProviderTranscriptAdapters.cs",
        "dotnet/Assembly.Infrastructure/Engine/Handoff/ClaudeSessionFile.cs",
        "dotnet/Assembly.Infrastructure/Engine/Handoff/CodexSessionFile.cs",
        "dotnet/Assembly.Infrastructure/Helper/HelperApiClient.cs",
        "dotnet/Assembly.Desktop/Serve/DesktopServe.cs",
    };

    [Fact]
    public void Only_Acp_layer_references_V1_or_Quirks()
    {
        List<string> violations = [];
        foreach (var assemblyName in ProductionAssemblies)
        {
            if (assemblyName != "Assembly.Application")
            {
                foreach (var reference in TypeReferences(assemblyName).Where(IsRestrictedAcpType))
                    violations.Add($"{assemblyName} references {reference}");
                continue;
            }
            violations.AddRange(FindIntraApplicationAcpBoundaryViolations());
        }
        Assert.True(violations.Count == 0,
            "Only Assembly.Application.Common.Acp may reference Common.Acp.V1 or Common.Acp.Quirks. "
            + "Keep generic V1↔V2 translation in Common/Acp/V1/ and per-provider adapter quirks in Common/Acp/Quirks/ behind AcpClient or AcpTranscriptNormalizer:\n"
            + string.Join('\n', violations));
    }

    [Fact]
    public void Acp_V1_Messages_and_V2_contain_no_provider_logic()
    {
        var acpRoot = Path.Combine(Root, "dotnet", "Assembly.Application", "Common", "Acp");
        IEnumerable<string> folders = ["V1", "V2", "Messages", "JsonRpc"];
        var files = folders
            .Select(sub => Path.Combine(acpRoot, sub))
            .Where(Directory.Exists)
            .SelectMany(SourceFiles)
            .Concat(Directory.EnumerateFiles(acpRoot, "AcpClient*.cs", SearchOption.TopDirectoryOnly))
            .Distinct(StringComparer.Ordinal);

        List<string> violations = [];
        foreach (var file in files)
        {
            var code = StripCSharpComments(File.ReadAllText(file));
            var lines = code.Split('\n');
            for (var i = 0; i < lines.Length; i++)
                if (AcpCoreProviderTokenPattern().IsMatch(lines[i]))
                    violations.Add($"{Relative(file)}:{i + 1}: {lines[i].Trim()}");
        }
        Assert.True(violations.Count == 0,
            "ACP core files (Common/Acp/V1, V2, Messages, JsonRpc, AcpClient*.cs) must contain zero provider-specific logic. "
            + "Put generic V1↔V2 protocol translation in Common/Acp/V1/ and provider-specific adapter quirks in Common/Acp/Quirks/:\n"
            + string.Join('\n', violations));
    }

    [Fact]
    public void No_provider_branching_or_lookup_outside_sanctioned_boundaries()
    {
        List<string> violations = [];
        foreach (var project in ProductionAssemblies)
        {
            var folder = Path.Combine(Root, "dotnet", project);
            if (!Directory.Exists(folder)) continue;
            foreach (var file in SourceFiles(folder))
            {
                var relative = Relative(file).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.StartsWith("dotnet/Assembly.Application/Common/Acp/Quirks/", StringComparison.Ordinal)
                    || SanctionedProviderFiles.Contains(relative))
                    continue;
                var code = StripCSharpComments(File.ReadAllText(file));
                var lines = code.Split('\n');
                for (var i = 0; i < lines.Length; i++)
                    if (ProviderBranchOrLookupPattern().IsMatch(lines[i]))
                        violations.Add($"{relative}:{i + 1}: {lines[i].Trim()}");
            }
        }
        Assert.True(violations.Count == 0,
            "Provider branching, dictionary lookups, and adapter wire tokens are forbidden outside sanctioned boundaries. "
            + "Move generic ACP V1↔V2 protocol translation to Common/Acp/V1/ and per-provider adapter quirks to Common/Acp/Quirks/:\n"
            + string.Join('\n', violations));
    }

    private static bool IsRestrictedAcpType(string fullName) =>
        fullName.StartsWith("Assembly.Application.Common.Acp.V1.", StringComparison.Ordinal)
        || fullName.StartsWith("Assembly.Application.Common.Acp.Quirks.", StringComparison.Ordinal);

    private static List<string> FindIntraApplicationAcpBoundaryViolations()
    {
        List<string> violations = [];
        using var stream = File.OpenRead(Load("Assembly.Application").Location);
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        var (singleByte, multiByte) = BuildOpCodeTables();

        foreach (var handle in md.TypeDefinitions)
        {
            var typeDef = md.GetTypeDefinition(handle);
            var ns = EnclosingNamespace(md, handle);
            var typeName = md.GetString(typeDef.Name);
            if (typeName == "<Module>" || ns.StartsWith("Assembly.Application.Common.Acp", StringComparison.Ordinal))
                continue;
            var owner = string.IsNullOrEmpty(ns) ? typeName : $"{ns}.{typeName}";

            if (!typeDef.BaseType.IsNil && RestrictedNameOf(md, typeDef.BaseType) is { } baseHit)
                violations.Add($"{owner} inherits {baseHit}");
            foreach (var iface in typeDef.GetInterfaceImplementations())
                if (RestrictedNameOf(md, md.GetInterfaceImplementation(iface).Interface) is { } ifaceHit)
                    violations.Add($"{owner} implements {ifaceHit}");
            foreach (var fieldHandle in typeDef.GetFields())
            {
                var field = md.GetFieldDefinition(fieldHandle);
                if (BlobMentionsRestrictedType(md, field.Signature) is { } fieldHit)
                    violations.Add($"{owner}.{md.GetString(field.Name)} references {fieldHit}");
            }
            foreach (var methodHandle in typeDef.GetMethods())
            {
                var method = md.GetMethodDefinition(methodHandle);
                var methodName = md.GetString(method.Name);
                if (BlobMentionsRestrictedType(md, method.Signature) is { } sigHit)
                    violations.Add($"{owner}.{methodName} signature references {sigHit}");
                if (method.RelativeVirtualAddress == 0) continue;
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                if (!body.LocalSignature.IsNil)
                {
                    var standAlone = md.GetStandaloneSignature(body.LocalSignature);
                    if (BlobMentionsRestrictedType(md, standAlone.Signature) is { } localHit)
                        violations.Add($"{owner}.{methodName} local references {localHit}");
                }
                foreach (var token in ReadIlTokens(body.GetILBytes() ?? [], singleByte, multiByte))
                {
                    var entity = MetadataTokens.EntityHandle(token);
                    if (RestrictedNameOf(md, entity) is { } ilHit)
                        violations.Add($"{owner}.{methodName} IL references {ilHit}");
                }
            }
        }
        return violations.Distinct(StringComparer.Ordinal).ToList();
    }

    private static string EnclosingNamespace(MetadataReader md, TypeDefinitionHandle handle)
    {
        var current = handle;
        while (true)
        {
            var def = md.GetTypeDefinition(current);
            var ns = md.GetString(def.Namespace);
            if (!string.IsNullOrEmpty(ns)) return ns;
            var declaring = def.GetDeclaringType();
            if (declaring.IsNil) return "";
            current = declaring;
        }
    }

    private static string? RestrictedNameOf(MetadataReader md, EntityHandle handle)
    {
        if (handle.IsNil) return null;
        return handle.Kind switch
        {
            HandleKind.TypeDefinition => FullTypeDefName(md, (TypeDefinitionHandle)handle) is { } td && IsRestrictedAcpType(td) ? td : null,
            HandleKind.TypeReference => FullTypeRefName(md, (TypeReferenceHandle)handle) is { } tr && IsRestrictedAcpType(tr) ? tr : null,
            HandleKind.TypeSpecification => BlobMentionsRestrictedType(md, md.GetTypeSpecification((TypeSpecificationHandle)handle).Signature),
            HandleKind.MethodDefinition => RestrictedNameOf(md, md.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType()),
            HandleKind.FieldDefinition => RestrictedNameOf(md, md.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType()),
            HandleKind.MemberReference => RestrictedNameOf(md, md.GetMemberReference((MemberReferenceHandle)handle).Parent)
                ?? BlobMentionsRestrictedType(md, md.GetMemberReference((MemberReferenceHandle)handle).Signature),
            HandleKind.MethodSpecification => RestrictedNameOf(md, md.GetMethodSpecification((MethodSpecificationHandle)handle).Method)
                ?? BlobMentionsRestrictedType(md, md.GetMethodSpecification((MethodSpecificationHandle)handle).Signature),
            _ => null,
        };
    }

    private static string FullTypeDefName(MetadataReader md, TypeDefinitionHandle handle)
    {
        var ns = EnclosingNamespace(md, handle);
        var name = md.GetString(md.GetTypeDefinition(handle).Name);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    private static string FullTypeRefName(MetadataReader md, TypeReferenceHandle handle)
    {
        var tr = md.GetTypeReference(handle);
        var ns = md.GetString(tr.Namespace);
        var name = md.GetString(tr.Name);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    private static string? BlobMentionsRestrictedType(MetadataReader md, BlobHandle blobHandle)
    {
        if (blobHandle.IsNil) return null;
        var reader = md.GetBlobReader(blobHandle);
        while (reader.RemainingBytes > 0)
        {
            var b = reader.ReadByte();
            if (b is 0x11 or 0x12) // ELEMENT_TYPE_VALUETYPE or ELEMENT_TYPE_CLASS followed by TypeDefOrRefOrSpec encoded token
            {
                var token = reader.ReadTypeHandle();
                if (!token.IsNil && RestrictedNameOf(md, token) is { } hit) return hit;
            }
        }
        return null;
    }

    private static (OpCode[] Single, OpCode[] Multi) BuildOpCodeTables()
    {
        var single = new OpCode[256];
        var multi = new OpCode[256];
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (field.GetValue(null) is not OpCode op) continue;
            var value = (ushort)op.Value;
            if (value < 0x100) single[value] = op;
            else if ((value & 0xff00) == 0xfe00) multi[value & 0xff] = op;
        }
        return (single, multi);
    }

    private static IEnumerable<int> ReadIlTokens(byte[] il, OpCode[] single, OpCode[] multi)
    {
        var i = 0;
        while (i < il.Length)
        {
            var b = il[i++];
            OpCode op;
            if (b == 0xfe && i < il.Length) op = multi[il[i++]];
            else op = single[b];

            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar: i += 1; break;
                case OperandType.InlineVar: i += 2; break;
                case OperandType.InlineBrTarget or OperandType.InlineI or OperandType.ShortInlineR or OperandType.InlineSig or OperandType.InlineString: i += 4; break;
                case OperandType.InlineI8 or OperandType.InlineR: i += 8; break;
                case OperandType.InlineSwitch:
                    if (i + 4 > il.Length) yield break;
                    var count = BitConverter.ToInt32(il, i);
                    i += 4 + count * 4;
                    break;
                case OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineTok or OperandType.InlineType:
                    if (i + 4 > il.Length) yield break;
                    yield return BitConverter.ToInt32(il, i);
                    i += 4;
                    break;
            }
        }
    }

    private static string StripCSharpComments(string source)
    {
        var sb = new StringBuilder(source.Length);
        var inString = false;
        var inVerbatim = false;
        var inChar = false;
        var inLineComment = false;
        var inBlockComment = false;
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';
            if (inLineComment) { if (c == '\n') { inLineComment = false; sb.Append(c); } continue; }
            if (inBlockComment) { if (c == '*' && next == '/') { inBlockComment = false; i++; } else if (c == '\n') sb.Append(c); continue; }
            if (inVerbatim) { sb.Append(c); if (c == '"') { if (next == '"') { sb.Append(next); i++; } else inVerbatim = false; } continue; }
            if (inString) { sb.Append(c); if (c == '\\' && i + 1 < source.Length) { sb.Append(next); i++; } else if (c == '"') inString = false; continue; }
            if (inChar) { sb.Append(c); if (c == '\\' && i + 1 < source.Length) { sb.Append(next); i++; } else if (c == '\'') inChar = false; continue; }
            if (c == '/' && next == '/') { inLineComment = true; i++; continue; }
            if (c == '/' && next == '*') { inBlockComment = true; i++; continue; }
            if (c == '@' && next == '"') { inVerbatim = true; sb.Append(c).Append(next); i++; continue; }
            if (c == '"') { inString = true; sb.Append(c); continue; }
            if (c == '\'') { inChar = true; sb.Append(c); continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static List<string> FindCrowdedFolders(string root) =>
        new[] { Path.Combine(root, "dotnet"), Path.Combine(root, "desktop", "src") }
            .SelectMany(top => Directory.EnumerateDirectories(top, "*", SearchOption.AllDirectories).Prepend(top))
            .Where(folder => !Skipped(folder))
            .Select(folder => (folder, count: Directory.GetFiles(folder).Length))
            .Where(folder => folder.count > MaxFilesPerFolder)
            .Select(folder => $"{Path.GetRelativePath(root, folder.folder)}: {folder.count}")
            .ToList();

    private static System.Reflection.Assembly Load(string name) => System.Reflection.Assembly.Load(new AssemblyName(name));

    private static List<string> OurReferences(string name) =>
        Load(name).GetReferencedAssemblies().Select(reference => reference.Name!)
            .Where(reference => reference.StartsWith("Assembly.", StringComparison.Ordinal)).Order().ToList();

    private static List<string> TypeReferences(string name)
    {
        using var stream = File.OpenRead(Load(name).Location);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return metadata.TypeReferences.Select(metadata.GetTypeReference)
            .Select(type => $"{metadata.GetString(type.Namespace)}.{metadata.GetString(type.Name)}").ToList();
    }

    /// <summary>Every <c>new StreamWriter(path, …)</c> or <c>new StreamReader(path, …)</c>: a constructor whose first parameter is a string.</summary>
    private static List<string> PathConstructors(string name)
    {
        using var stream = File.OpenRead(Load(name).Location);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var found = new List<string>();
        foreach (var handle in metadata.MemberReferences)
        {
            var member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference || metadata.GetString(member.Name) != ".ctor")
                continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
            var typeName = $"{metadata.GetString(type.Namespace)}.{metadata.GetString(type.Name)}";
            if (typeName is not ("System.IO.StreamWriter" or "System.IO.StreamReader"))
                continue;
            var signature = metadata.GetBlobReader(member.Signature);
            signature.ReadSignatureHeader();
            if (signature.ReadCompressedInteger() > 0 && signature.ReadSignatureTypeCode() == SignatureTypeCode.Void
                && signature.ReadSignatureTypeCode() == SignatureTypeCode.String)
                found.Add($"new {typeName}(string, …)");
        }
        return found;
    }

    private static IEnumerable<string> SourceFiles(string folder) =>
        Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Where(file => !Skipped(file));

    private static string Expected(string project, string folder, string file)
    {
        var sub = Path.GetRelativePath(folder, Path.GetDirectoryName(file)!);
        return sub == "." ? project : $"{project}.{sub.Replace(Path.DirectorySeparatorChar, '.')}";
    }

    private static string? NamespaceOf(string file) =>
        NamespacePattern().Match(File.ReadAllText(file)) is { Success: true } match ? match.Groups[1].Value : null;

    private static bool Skipped(string path) =>
        path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "node_modules");

    private static string Relative(string path) => Path.GetRelativePath(Root, path);

    private static string FindRoot([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        for (var folder = new DirectoryInfo(Path.GetDirectoryName(source)!); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "dotnet", "Assembly.slnx"))
                && Directory.Exists(Path.Combine(folder.FullName, "desktop", "src")))
                return folder.FullName;
        throw new InvalidOperationException("The repo root isn't above the test's folder.");
    }

    [GeneratedRegex(@"^\s*namespace\s+([\w.]+)\s*;", RegexOptions.Multiline)]
    private static partial Regex NamespacePattern();

    [GeneratedRegex(@"(?i)\b(claude|codex|antigravity|agy|muse)\b|claudeCode|_claude/|claude-agent-acp|codex-acp|antigravity-acp")]
    private static partial Regex AcpCoreProviderTokenPattern();

    [GeneratedRegex(@"(?:[!=]=\s*""(codex|claude|antigravity|agy|muse)""|""(codex|claude|antigravity|agy|muse)""\s*[!=]=|\b(?:case|is(?:\s+not)?)\s+""(codex|claude|antigravity|agy|muse)""|""(codex|claude|antigravity|agy|muse)""[^=]*=>|\[\s*""(codex|claude|antigravity|agy|muse)""\s*\]|(?:\.|string\.)(?:Equals|Contains|StartsWith|EndsWith|TryGetValue|ContainsKey)\s*\([^)]*""(codex|claude|antigravity|agy|muse)""|""(?:@agentclientprotocol/)?(?:claude-agent-acp|codex-acp|antigravity-acp)""|""claudeCode""|""_claude/)")]
    private static partial Regex ProviderBranchOrLookupPattern();
}
