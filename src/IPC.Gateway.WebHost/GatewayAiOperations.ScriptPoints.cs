using IPC.EdgeGateway;
using IPC.Plc.Communication.Core;
using IPC.Runtime.Configuration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiOperations
{
    private static (string Path, string SourcePath, TagConfig Tag) ScriptPoint(ProjectConfig project, string? path, bool english) =>
        new ScriptPointResolver(project, english).Resolve(path);

    internal static Func<string?, string?> ScriptPointNameLookup(ProjectConfig project) =>
        new ScriptPointResolver(project, false).Describe;

    private static (string SourceCode, string[] WritePaths, bool HasDynamicWrite) RewriteScriptPointPaths(ProjectConfig project, string sourceCode, bool english)
    {
        var root = CSharpSyntaxTree.ParseText(sourceCode, new CSharpParseOptions(kind: SourceCodeKind.Script)).GetRoot();
        if (root.ContainsDiagnostics)
            return (sourceCode, [], false); // The script compiler reports the original syntax error.

        var rewriter = new ScriptPointPathRewriter(new ScriptPointResolver(project, english));
        var withNamedLocals = rewriter.RewritePathLocals(root);
        return (rewriter.Visit(withNamedLocals)!.ToFullString(), rewriter.WritePaths.ToArray(), rewriter.HasDynamicWrite);
    }

    private sealed record ScriptPointCandidate(string? ChannelName, DeviceConfig Device, GroupConfig? Group, TagConfig Tag)
    {
        public string IdPath => $"{Device.ChannelId}/{Device.Id}/{Group?.Id ?? ""}/{Tag.Id}";

        public string? NamePath => CanUseName(ChannelName) && CanUseName(Device.Name) && CanUseName(Tag.Name) &&
            (Group == null || CanUseName(Group.Name)) ? $"{ChannelName}/{Device.Name}/{Group?.Name ?? ""}/{Tag.Name}" : null;

        public string HistoryPath => HistoryValuePath.Build(ChannelName, Device.Name, Group?.Name, Tag.Name);

        public bool Matches(string[] parts) =>
            MatchesSegment(parts[0], Device.ChannelId, ChannelName) &&
            MatchesSegment(parts[1], Device.Id, Device.Name) &&
            (Group == null ? parts[2].Length == 0 : parts[2].Length != 0 && MatchesSegment(parts[2], Group.Id, Group.Name)) &&
            MatchesSegment(parts[3], Tag.Id, Tag.Name);

        private static bool MatchesSegment(string part, string id, string? name) => ExactId(id, part) || ExactId(part, name);

        private static bool CanUseName(string? name) => !string.IsNullOrWhiteSpace(name) &&
            name.Trim().Length == name.Length && !name.Contains('/') && !name.Any(char.IsControl);
    }

    private sealed class ScriptPointResolver(ProjectConfig project, bool english)
    {
        private readonly Dictionary<string, (string Path, string SourcePath, TagConfig Tag)> _resolved = new(StringComparer.OrdinalIgnoreCase);
        private ScriptPointCandidate[]? _candidates;

        public (string Path, string SourcePath, TagConfig Tag) Resolve(string? path)
        {
            string requested = Required(path, 512);
            if (_resolved.TryGetValue(requested, out var known)) return known;

            var point = FindPoint(requested) ?? throw new GatewayAiException("AI_SCRIPT_POINT_NOT_FOUND", english
                ? "The script point was not found. Use its configured full name path."
                : "找不到脚本点位，请使用已配置的完整名称路径。", 422);
            string namePath = point.NamePath ?? string.Empty;
            if (namePath.Length is 0 or > 512)
                throw new GatewayAiException("AI_SCRIPT_POINT_NAME_INVALID", english
                    ? "The configured names cannot form a script point path. Use names without slashes or surrounding spaces."
                    : "当前名称无法组成脚本点位路径，请使用不带斜杠或首尾空格的名称。", 422);
            string[] names = namePath.Split('/');
            if (!ReferenceEquals(FindUnique(candidate => candidate.Matches(names)), point)) throw Ambiguous();
            return _resolved[requested] = (point.IdPath, namePath, point.Tag);
        }

        public string? Describe(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try { return FindPoint(path.Trim())?.HistoryPath; }
            catch (GatewayAiException) { return null; }
        }

        private ScriptPointCandidate? FindPoint(string requested)
        {
            string[] parts = requested.Split('/', StringSplitOptions.TrimEntries);
            ScriptPointCandidate? point = null;
            if (parts.Length == 4 && parts[0].Length > 0 && parts[1].Length > 0 && parts[3].Length > 0)
            {
                string idPath = string.Join('/', parts);
                point = FindUnique(candidate => ExactId(candidate.IdPath, idPath)) ?? FindUnique(candidate => candidate.Matches(parts));
            }
            if (point == null && HistoryValuePath.IsValid(requested))
                point = FindUnique(candidate => ExactId(candidate.HistoryPath, requested));
            return point;
        }

        private ScriptPointCandidate? FindUnique(Func<ScriptPointCandidate, bool> match)
        {
            var matches = Candidates.Where(match).Take(2).ToArray();
            if (matches.Length > 1)
                throw Ambiguous();
            return matches.FirstOrDefault();
        }

        private GatewayAiException Ambiguous() => new("AI_SCRIPT_POINT_AMBIGUOUS", english
            ? "The point name path is ambiguous. Check the channel, device, group and point names."
            : "点位名称路径无法唯一定位，请检查通道、设备、分组和点位名称。", 422);

        private ScriptPointCandidate[] Candidates => _candidates ??= BuildCandidates();

        private ScriptPointCandidate[] BuildCandidates()
        {
            var channelNames = project.Channels.ToDictionary(channel => channel.Id, channel => channel.Name, StringComparer.OrdinalIgnoreCase);
            var points = new List<ScriptPointCandidate>();
            foreach (var device in project.Devices)
            {
                string? channelName = channelNames.GetValueOrDefault(device.ChannelId);
                points.AddRange(device.Tags.Select(tag => new ScriptPointCandidate(channelName, device, null, tag)));
                foreach (var group in device.Groups)
                    points.AddRange(group.Tags.Select(tag => new ScriptPointCandidate(channelName, device, group, tag)));
            }
            return points.ToArray();
        }
    }

    private sealed class ScriptPointPathRewriter(ScriptPointResolver resolver) : CSharpSyntaxRewriter
    {
        public HashSet<string> WritePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool HasDynamicWrite { get; private set; }

        public SyntaxNode RewritePathLocals(SyntaxNode root)
        {
            var references = root.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .SelectMany(invocation => PointArguments(invocation).Arguments)
                .Select(argument => argument.Expression)
                .OfType<IdentifierNameSyntax>().ToArray();
            if (references.Length == 0) return root;

            // Bind uses to their declarations, including top-level variables in C# script mode.
            var symbols = CSharpCompilation.CreateScriptCompilation("ScriptPointPaths", root.SyntaxTree)
                .GetSemanticModel(root.SyntaxTree);
            var declarations = references.SelectMany(reference => symbols.GetSymbolInfo(reference).Symbol?.DeclaringSyntaxReferences ?? [])
                .Select(declaration => declaration.GetSyntax()).OfType<VariableDeclaratorSyntax>()
                .Where(declaration => declaration.Initializer != null).Distinct();
            var nameRewriter = new PathInitializerRewriter(resolver);
            return root.ReplaceNodes(declarations, (_, variable) => nameRewriter.Visit(variable)!);
        }

        private sealed class PathInitializerRewriter(ScriptPointResolver resolver) : CSharpSyntaxRewriter
        {
            public override SyntaxNode VisitLiteralExpression(LiteralExpressionSyntax node)
            {
                if (node.Token.Value is not string text || !text.Contains('/') && !HistoryValuePath.IsValid(text)) return node;
                var point = resolver.Describe(text);
                if (point == null) return node;
                return NamedPath(node, resolver.Resolve(text).SourcePath);
            }
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
            var (arguments, write, snapshot) = PointArguments(visited);
            if (arguments.Length == 0) return visited;
            var rewritten = visited.ArgumentList.ReplaceNodes(arguments, (argument, _) => argument.WithExpression(snapshot
                ? RewriteSnapshotPath(argument.Expression) : RewritePath(argument.Expression, write)));
            return visited.WithArgumentList(rewritten);
        }

        private static (ArgumentSyntax[] Arguments, bool Write, bool Snapshot) PointArguments(InvocationExpressionSyntax invocation)
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receiver } member ||
                invocation.ArgumentList.Arguments.Count == 0)
                return ([], false, false);
            string api = receiver.Identifier.ValueText;
            string method = member.Name.Identifier.ValueText;
            var arguments = invocation.ArgumentList.Arguments;
            if (api == "Tags" && method == "Snapshot")
                return (arguments.ToArray(), false, true);

            bool write = api == "Tags" && method == "WriteAsync" || api == "Writes" && method is "SetAsync" or "WriteAsync";
            bool read = api == "Tags" && method is "Read" or "ReadDouble" or "ReadInt32" or "ReadBoolean" or "ReadString";
            if (!write && !read) return ([], false, false);

            var pathArgument = arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == "path") ??
                (arguments[0].NameColon == null ? arguments[0] : null);
            return (pathArgument == null ? [] : [pathArgument], write, false);
        }

        private ExpressionSyntax RewriteSnapshotPath(ExpressionSyntax expression) => expression switch
        {
            ParenthesizedExpressionSyntax parenthesized => parenthesized.WithExpression(RewriteSnapshotPath(parenthesized.Expression)),
            ImplicitArrayCreationExpressionSyntax array => array.WithInitializer(RewritePaths(array.Initializer)),
            ArrayCreationExpressionSyntax { Initializer: { } initializer } array => array.WithInitializer(RewritePaths(initializer)),
            CollectionExpressionSyntax collection => collection.WithElements(SyntaxFactory.SeparatedList(collection.Elements.Select(element =>
                element is ExpressionElementSyntax item ? item.WithExpression(RewritePath(item.Expression, false)) : element),
                collection.Elements.GetSeparators())),
            _ => RewritePath(expression, false)
        };

        private InitializerExpressionSyntax RewritePaths(InitializerExpressionSyntax initializer) => initializer.WithExpressions(
            SyntaxFactory.SeparatedList(initializer.Expressions.Select(path => RewritePath(path, false)), initializer.Expressions.GetSeparators()));

        private ExpressionSyntax RewritePath(ExpressionSyntax expression, bool write)
        {
            if (expression is ParenthesizedExpressionSyntax parenthesized)
                return parenthesized.WithExpression(RewritePath(parenthesized.Expression, write));
            if (expression is ConditionalExpressionSyntax conditional)
                return conditional.WithWhenTrue(RewritePath(conditional.WhenTrue, write))
                    .WithWhenFalse(RewritePath(conditional.WhenFalse, write));
            if (expression is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.StringLiteralExpression))
            {
                HasDynamicWrite |= write;
                return expression;
            }

            var point = resolver.Resolve(literal.Token.ValueText);
            if (write)
            {
                if (point.Tag.IsVirtual || point.Tag.AccessMode == TagAccessMode.ReadOnly)
                    throw new GatewayAiException("AI_SCRIPT_POINT_NOT_WRITABLE", "脚本写入目标必须是真实且可写的已配置点位。", 422);
                WritePaths.Add(point.Path);
            }
            else if (point.Tag.AccessMode == TagAccessMode.WriteOnly)
            {
                throw new GatewayAiException("AI_SCRIPT_POINT_NOT_READABLE", "脚本不能读取仅写点位。", 422);
            }

            return NamedPath(literal, point.SourcePath);
        }

        private static LiteralExpressionSyntax NamedPath(LiteralExpressionSyntax literal, string path) =>
            path == literal.Token.ValueText ? literal :
            SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(path)).WithTriviaFrom(literal);
    }
}
