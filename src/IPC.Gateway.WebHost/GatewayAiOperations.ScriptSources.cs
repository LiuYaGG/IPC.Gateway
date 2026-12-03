using IPC.Gateway.Scripting.Application;
using IPC.Gateway.Scripting.Models;
using IPC.Plc.Communication.Core;
using IPC.Runtime.Configuration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiOperations
{
    private const int MaxNativeScriptCharacters = 24_000;

    private static void ConfigureNativeScriptPlan(ProjectConfig project, ScriptCenterOverview overview,
        GatewayScriptDefinition script, GatewayScriptType type, ScriptPlan plan, bool english,
        List<ScriptDatabaseWriteTarget> writeTargets)
    {
        string source = plan.SourceCode?.Trim() ?? string.Empty;
        if (source.Length is 0 or > MaxNativeScriptCharacters || source.Contains('\0') ||
            GatewayAiModelData.CleanText(source) != source)
            throw ScriptSourceInvalid(english, "Provide a C# draft of up to 24,000 characters without credentials.",
                "请提供不超过 24,000 字符且不含凭据的 C# 草稿。");
        if (plan.Expression != null || plan.TargetId != null || plan.TargetName != null || plan.Operation != null || plan.Values != null ||
            plan.Keys != null || plan.Writes != null)
            throw ScriptSourceInvalid(english, "Use sourceCode or the structured plan fields on their own.",
                "请单独使用 sourceCode 或结构化方案字段。");
        if (type != GatewayScriptType.ValueTransform && (plan.InputDataType != null || plan.OutputDataType != null ||
                plan.Scope != null || plan.TransformTimeoutMilliseconds.HasValue) ||
            type != GatewayScriptType.TagLinkage && (plan.AllowedWriteTagPaths != null || plan.MaxWritesPerExecution.HasValue))
            throw ScriptSourceInvalid(english, "The optional fields must apply to the selected script type.",
                "可选字段必须适用于所选脚本类型。");

        script.ScriptType = type;
        if (type == GatewayScriptType.ValueTransform)
        {
            ConfigureNativeValueTransform(script, plan, english);
            script.SourceCode = source;
            return;
        }

        if (type == GatewayScriptType.DatabaseWrite)
            source = RewriteScriptDatabaseTargets(source, overview.Targets, english, writeTargets);

        var rewritten = RewriteScriptPointPaths(project, source, english);
        if (rewritten.SourceCode.Length > MaxNativeScriptCharacters ||
            GatewayAiModelData.CleanText(rewritten.SourceCode) != rewritten.SourceCode)
            throw ScriptSourceInvalid(english, "The resolved C# draft is too long or includes protected text.",
                "解析后的 C# 草稿超出长度限制或含受保护的文本。");
        script.SourceCode = rewritten.SourceCode;
        if (type == GatewayScriptType.TagLinkage)
            ConfigureNativeLinkage(project, script, plan, rewritten.WritePaths, rewritten.HasDynamicWrite, english);
    }

    private static void ConfigureNativeValueTransform(GatewayScriptDefinition script, ScriptPlan plan, bool english)
    {
        if (plan.Scope != null)
        {
            if (!Enum.TryParse(plan.Scope, out ValueTransformScriptScope scope) || !Enum.IsDefined(scope) ||
                scope.ToString() != plan.Scope)
                throw ScriptSourceInvalid(english, "Select RuleEngine, TagCleaning, or Both for scope.",
                    "请选择规则引擎、数据清洗或两者作为使用范围。");
            script.ValueTransformScope = scope;
        }

        script.InputDataType = GatewayScriptManager.ValidateValueDataType(plan.InputDataType ?? script.InputDataType,
            english ? "Input data type" : "输入数据类型");
        script.OutputDataType = GatewayScriptManager.ValidateValueDataType(plan.OutputDataType ?? script.OutputDataType,
            english ? "Output data type" : "输出数据类型");
        if (plan.TransformTimeoutMilliseconds is { } timeout)
        {
            if (timeout is < 10 or > 5000)
                throw ScriptSourceInvalid(english, "Set the value-processing timeout between 10 and 5000 milliseconds.",
                    "请将值处理执行超时设在 10 至 5000 毫秒之间。");
            script.TransformTimeoutMilliseconds = timeout;
        }
    }

    private static void ConfigureNativeLinkage(ProjectConfig project, GatewayScriptDefinition script, ScriptPlan plan,
        string[] literalWrites, bool hasDynamicWrite, bool english)
    {
        if (plan.AllowedWriteTagPaths is { Length: 0 })
            throw ScriptSourceInvalid(english, "Select at least one allowed point for a linkage script.",
                "点位联动脚本至少需指定一个允许写入的点位。");
        if (plan.AllowedWriteTagPaths == null && (hasDynamicWrite || literalWrites.Length == 0))
            throw ScriptSourceInvalid(english, "Supply allowedWriteTagPaths for a computed linkage destination.",
                "使用计算得到的写入路径时，请在 allowedWriteTagPaths 中指定允许写入的点位。");
        var allowedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in plan.AllowedWriteTagPaths ?? literalWrites)
        {
            var point = ScriptPoint(project, path, english);
            if (point.Tag.IsVirtual || point.Tag.AccessMode == TagAccessMode.ReadOnly)
                throw ScriptSourceInvalid(english, "Each allowed write point must be a writable configured point.",
                    "允许写入的点位必须是已配置且可写的实际点位。");
            allowedPaths.Add(point.Path);
        }
        if (!literalWrites.All(allowedPaths.Contains))
            throw ScriptSourceInvalid(english, "The source writes to a point outside the proposed allowlist.",
                "草稿会写入允许列表外的点位。");
        script.AllowedWriteTagPaths = allowedPaths.ToList();

        if (plan.MaxWritesPerExecution is { } maxWrites)
        {
            if (maxWrites is < 1 or > 100)
                throw ScriptSourceInvalid(english, "Set the maximum number of writes per execution between 1 and 100.",
                    "每次执行的最大写入次数须在 1 至 100 之间。");
            script.MaxWritesPerExecution = maxWrites;
        }
    }

    private static string RewriteScriptDatabaseTargets(string source, IReadOnlyCollection<ScriptDatabaseWriteTarget> targets, bool english,
        List<ScriptDatabaseWriteTarget> writeTargets)
    {
        var syntax = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(kind: SourceCodeKind.Script)).GetRoot();
        if (syntax.ContainsDiagnostics) return source;

        var replacements = new Dictionary<LiteralExpressionSyntax, string>();
        foreach (var reference in syntax.DescendantNodes().OfType<IdentifierNameSyntax>()
                     .Where(identifier => identifier.Identifier.ValueText == "Database" &&
                         identifier.Parent is not (NameEqualsSyntax or NameColonSyntax) &&
                         (identifier.Parent is not MemberAccessExpressionSyntax access || access.Name != identifier)))
        {
            if (reference.Parent is not MemberAccessExpressionSyntax member || member.Expression != reference ||
                member.Name.Identifier.ValueText is not ("InsertAsync" or "UpdateAsync") ||
                member.Parent is not InvocationExpressionSyntax invocation || invocation.Expression != member)
                throw ScriptSourceInvalid(english, "Call the database write API directly through Database.InsertAsync or Database.UpdateAsync.",
                    "请直接通过 Database.InsertAsync 或 Database.UpdateAsync 调用数据库写入接口。");

            var arguments = invocation.ArgumentList.Arguments;
            var targetArgument = arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText == "targetId") ??
                arguments.FirstOrDefault(argument => argument.NameColon == null);
            ExpressionSyntax? targetExpression = targetArgument?.Expression;
            while (targetExpression is ParenthesizedExpressionSyntax parenthesized) targetExpression = parenthesized.Expression;
            if (targetExpression is not LiteralExpressionSyntax literal || literal.Token.Value is not string targetReference)
                throw ScriptSourceInvalid(english, "Use the configured database write target name as a quoted string.",
                    "请使用引号包住已配置的数据库写入目标名称。");

            var target = ResolveNamedWriteTarget(targets, targetReference, english);

            bool allowsOperation = member.Name.Identifier.ValueText == "InsertAsync" ? target.AllowInsert : target.AllowUpdate;
            if (!allowsOperation)
                throw ScriptSourceInvalid(english, "The configured target does not allow the requested database operation.",
                    "该写入目标未允许草稿请求的数据库操作。");
            if (!writeTargets.Contains(target)) writeTargets.Add(target);
            replacements.Add(literal, target.Name);
        }
        return syntax.ReplaceNodes(replacements.Keys, (literal, _) =>
            SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(replacements[literal]))
                .WithTriviaFrom(literal)).ToFullString();
    }

    private static ScriptDatabaseWriteTarget ResolveNamedWriteTarget(IEnumerable<ScriptDatabaseWriteTarget> targets,
        string? reference, bool english)
    {
        var target = ScriptDatabaseWriteTarget.FindUniqueReference(targets, Required(reference, 256));
        if (target == null || !target.Enabled || string.IsNullOrWhiteSpace(target.Name) ||
            !ReferenceEquals(target, ScriptDatabaseWriteTarget.FindUniqueReference(targets, target.Name)))
            throw ScriptSourceInvalid(english, "Select an enabled database write target with a unique name.",
                "请选择已启用且名称可以唯一定位的数据库写入目标。");
        return target;
    }

    private static GatewayAiException ScriptSourceInvalid(bool english, string englishMessage, string chineseMessage) =>
        new("AI_SCRIPT_SOURCE_INVALID", english ? englishMessage : chineseMessage, 422);
}
