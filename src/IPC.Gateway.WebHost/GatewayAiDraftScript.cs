using IPC.Gateway.Scripting.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiDraftService
{
    private const string ScriptInstructions = """
        Generate a gateway ValueTransform script draft as a single pure C# expression evaluated against the current input value. Return exactly one JSON object, without Markdown. Use the user's language for the name and summary.
        Example: {"name":"Scale temperature","summary":"Convert Celsius to Fahrenheit.","expression":"Input.AsDouble() * 1.8 + 32","inputDataType":"Double","outputDataType":"Double","scope":"Both"}
        Types: Bool, Byte, UInt8, Int8, Int16, UInt16, Int32, UInt32, Int64, UInt64, Float, Double, Decimal, String. Optional scope: Both, RuleEngine, TagCleaning.
        You may use literals, parentheses, arithmetic, comparisons, Boolean logic, conditionals, and primitive casts. Allowed input reads: Input.ValueText, Input.DataType, Input.Quality, Input.AsDouble(), Input.AsInt32(), Input.AsInt64(), Input.AsBoolean(), Input.AsString(). Each Input conversion accepts one optional fallback of the same type.
        Use Math.Abs, Math.Clamp, Math.Min, Math.Max, Math.Round, Math.Floor, Math.Ceiling, Math.Truncate, Math.Sqrt, Math.Pow, Math.Log, Math.Log10, Math.Exp, Math.Sin, Math.Cos, Math.Tan, Math.Sign and Math.PI, Math.E, Math.Tau. String methods allowed: Trim, ToUpperInvariant, ToLowerInvariant, StartsWith, EndsWith, Contains, Substring. Property Length is allowed. Do not return declarations, code blocks, or a return statement.
        For an unsupported request, including scripts that modify point values, write a database, access files or networks, or use host APIs, return {"unsupportedReason":"brief explanation in the user's language"}.
        """;

    private static readonly HashSet<string> ScriptDataTypes = new(StringComparer.Ordinal)
    {
        "Bool", "Byte", "UInt8", "Int8", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64",
        "Float", "Double", "Decimal", "String"
    };

    private static readonly HashSet<string> MathMethods = new(StringComparer.Ordinal)
    {
        "Abs", "Clamp", "Min", "Max", "Round", "Floor", "Ceiling", "Truncate", "Sqrt", "Pow", "Log", "Log10",
        "Exp", "Sin", "Cos", "Tan", "Sign"
    };

    private sealed record ScriptProposal(string? Name, string? Summary, string? Expression,
        string? InputDataType, string? OutputDataType, string? Scope, string? UnsupportedReason);

    private async Task<GatewayAiDraft> ValidateScriptAsync(ScriptProposal proposal, CancellationToken token)
    {
        EnsureSupported(proposal.UnsupportedReason);
        string name = ReadText(proposal.Name, 100, "脚本名称");
        string summary = ReadText(proposal.Summary, 500, "脚本说明");
        if (proposal.InputDataType is not { } inputType || !ScriptDataTypes.Contains(inputType) ||
            proposal.OutputDataType is not { } outputType || !ScriptDataTypes.Contains(outputType))
            throw Invalid("值处理脚本的输入或输出数据类型无效。");
        string scope = proposal.Scope ?? "Both";
        if (!Enum.TryParse<ValueTransformScriptScope>(scope, out var scriptScope) || !Enum.IsDefined(scriptScope) || scriptScope.ToString() != scope)
            throw Invalid("值处理脚本的使用范围无效。");

        // Limit model output to a pure expression before passing it to the native C# compiler.
        string expression = NormalizeValueExpression(proposal.Expression);

        var draft = new GatewayScriptDefinition
        {
            Name = name, Description = summary, Enabled = false, ScriptType = GatewayScriptType.ValueTransform,
            ValueTransformScope = scriptScope, NodeCategory = scriptScope == ValueTransformScriptScope.TagCleaning ? "" : "处理",
            InputDataType = inputType, OutputDataType = outputType,
            SourceCode = $"return Success({expression});"
        };
        var validation = await scripts.ValidateAsync(draft.SourceCode, draft.ScriptType, token);
        if (!validation.Success) throw Invalid("脚本草稿未通过编译检查。" + string.Join("；", validation.Errors.Take(3)));
        return new GatewayAiDraft(name, summary, "scripts", draft,
            [$"{inputType} → {outputType} · {scope}", expression, .. validation.Warnings.Take(3)],
            new GatewayAiDraftRevision(proposal with { Name = name, Summary = summary, Scope = scope },
                new Dictionary<string, IPC.Gateway.Core.Gateway.GatewayPointIdentity>(StringComparer.Ordinal)));
    }

    internal static string NormalizeValueExpression(string? input)
    {
        string expression = input?.Trim() ?? "";
        if (expression.Length is 0 or > 1000 || GatewayAiModelData.CleanText(expression) != expression)
            throw Invalid("值处理表达式为空、超出长度限制或包含受保护数据。");
        var syntax = SyntaxFactory.ParseExpression(expression, consumeFullText: true);
        if (syntax.ContainsDiagnostics || syntax.DescendantTrivia().Any(trivia => !trivia.IsKind(SyntaxKind.WhitespaceTrivia) &&
            !trivia.IsKind(SyntaxKind.EndOfLineTrivia)) || !IsPureExpression(syntax, 0))
            throw Invalid("模型未返回受支持的纯值处理表达式。");
        return syntax.NormalizeWhitespace().ToFullString();
    }

    private static bool IsPureExpression(ExpressionSyntax expression, int depth)
    {
        if (depth >= 24) return false;
        bool Valid(ExpressionSyntax operand) => IsPureExpression(operand, depth + 1);

        return expression switch
        {
            LiteralExpressionSyntax literal => literal.Kind() is SyntaxKind.NumericLiteralExpression or SyntaxKind.StringLiteralExpression or
                SyntaxKind.CharacterLiteralExpression or SyntaxKind.TrueLiteralExpression or SyntaxKind.FalseLiteralExpression,
            ParenthesizedExpressionSyntax parens => Valid(parens.Expression),
            PrefixUnaryExpressionSyntax unary => (unary.Kind() is SyntaxKind.UnaryPlusExpression or SyntaxKind.UnaryMinusExpression or
                SyntaxKind.LogicalNotExpression or SyntaxKind.BitwiseNotExpression) && Valid(unary.Operand),
            BinaryExpressionSyntax binary => (binary.Kind() is SyntaxKind.AddExpression or SyntaxKind.SubtractExpression or
                SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression or SyntaxKind.ModuloExpression or SyntaxKind.EqualsExpression or
                SyntaxKind.NotEqualsExpression or SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression or
                SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.LogicalAndExpression or
                SyntaxKind.LogicalOrExpression or SyntaxKind.BitwiseAndExpression or SyntaxKind.BitwiseOrExpression or
                SyntaxKind.ExclusiveOrExpression or SyntaxKind.LeftShiftExpression or SyntaxKind.RightShiftExpression) &&
                Valid(binary.Left) && Valid(binary.Right),
            ConditionalExpressionSyntax ternary => Valid(ternary.Condition) && Valid(ternary.WhenTrue) && Valid(ternary.WhenFalse),
            CastExpressionSyntax { Type: PredefinedTypeSyntax type } cast => (type.Keyword.Kind() is SyntaxKind.BoolKeyword or
                SyntaxKind.ByteKeyword or SyntaxKind.SByteKeyword or SyntaxKind.ShortKeyword or SyntaxKind.UShortKeyword or SyntaxKind.IntKeyword or
                SyntaxKind.UIntKeyword or SyntaxKind.LongKeyword or SyntaxKind.ULongKeyword or SyntaxKind.FloatKeyword or SyntaxKind.DoubleKeyword or
                SyntaxKind.DecimalKeyword or SyntaxKind.StringKeyword or SyntaxKind.CharKeyword) && Valid(cast.Expression),
            MemberAccessExpressionSyntax { Name: IdentifierNameSyntax property } member => property.Identifier.ValueText switch
            {
                "ValueText" or "DataType" or "Quality" => IsIdentifier(member.Expression, "Input"),
                "PI" or "E" or "Tau" => IsIdentifier(member.Expression, "Math"),
                "Length" => Valid(member.Expression),
                _ => false
            },
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: IdentifierNameSyntax name } target } call =>
                IsPureMethod(target.Expression, name.Identifier.ValueText, Valid) && call.ArgumentList.Arguments.Count <= 3 &&
                call.ArgumentList.Arguments.All(argument => argument.NameColon == null && argument.RefKindKeyword.RawKind == 0 && Valid(argument.Expression)),
            _ => false
        };
    }

    private static bool IsPureMethod(ExpressionSyntax owner, string method, Func<ExpressionSyntax, bool> valid)
    {
        if (IsIdentifier(owner, "Input")) return method is "AsDouble" or "AsInt32" or "AsInt64" or "AsBoolean" or "AsString";
        if (IsIdentifier(owner, "Math")) return MathMethods.Contains(method);
        return (method is "Trim" or "ToUpperInvariant" or "ToLowerInvariant" or "StartsWith" or "EndsWith" or "Contains" or
            "Substring") && valid(owner);
    }

    private static bool IsIdentifier(ExpressionSyntax expression, string name) =>
        expression is IdentifierNameSyntax identifier && identifier.Identifier.ValueText == name;
}
