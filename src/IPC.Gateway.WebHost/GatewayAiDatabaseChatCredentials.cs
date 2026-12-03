using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IPC.Gateway.WebHost;

internal static partial class GatewayAiDatabaseChatCredentials
{
    private const string Mask = "[redacted]";

    public static string Redact(string text) => Redact(text, out _);

    public static string Redact(string text, out string? password)
    {
        password = null;
        var redacted = new StringBuilder(text.Length);
        int written = 0;
        bool ambiguous = false;
        foreach (Match label in PasswordLabel().Matches(text))
        {
            if (label.Index < written) continue;
            int start = label.Index + label.Length;
            if (start == text.Length || IsSeparator(text[start])) continue;
            int end = ReadValue(text, start, label.Groups["json"].Success, out string? value, out char closer);
            if (end <= start) continue;
            if (closer == '\0' && label.Groups["prose"].Success && value != null &&
                DescriptiveValue().IsMatch(value.TrimEnd('.', '?', '!', ':'))) continue;

            redacted.Append(text, written, start - written);
            if (closer != '\0' && value != null) redacted.Append(text[start]);
            redacted.Append(Mask);
            if (closer != '\0' && value != null) redacted.Append(closer);
            written = end;
            if (!IsDatabaseField(text, label.Index) || !HasConcreteValue(value)) continue;
            if (password != null && !string.Equals(password, value, StringComparison.Ordinal)) ambiguous = true;
            password = value;
        }

        if (ambiguous) password = null;
        return written == 0 ? text : redacted.Append(text, written, text.Length - written).ToString();
    }

    private static int ReadValue(string text, int start, bool quotedJson, out string? value, out char closer)
    {
        char opener = text[start];
        closer = opener switch { '“' => '”', '‘' => '’', '\'' or '"' or '`' => opener, _ => '\0' };
        if (closer == '\0')
        {
            int end = start;
            while (end < text.Length && !char.IsWhiteSpace(text[end]) && !IsSeparator(text[end])) end++;
            value = text[start..end];
            return end;
        }

        var decoded = new StringBuilder();
        for (int index = start + 1; index < text.Length; index++)
        {
            char current = text[index];
            if (current is '\r' or '\n')
            {
                value = null;
                return index;
            }
            if (quotedJson && opener == '"' && current == '\\' && index + 1 < text.Length && text[index + 1] is not ('\r' or '\n'))
            {
                decoded.Append(current).Append(text[++index]);
                continue;
            }
            if (current != closer)
            {
                decoded.Append(current);
                continue;
            }
            if (!quotedJson && index + 1 < text.Length && text[index + 1] == closer)
            {
                decoded.Append(closer);
                index++;
                continue;
            }

            if (quotedJson && opener == '"')
            {
                try { value = JsonSerializer.Deserialize<string>(text[start..(index + 1)]); }
                catch (JsonException) { value = null; }
            }
            else value = decoded.ToString();
            return index + 1;
        }
        value = null;
        return text.Length;
    }

    private static bool IsSeparator(char character) => character is ';' or '；' or ',' or '，' or '、' or '。' or '！' or '？' or '}';

    private static bool HasConcreteValue(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 4096 &&
        !value.Any(char.IsControl) && !value.All(character => character is '*' or '＊' or '•' or '●') &&
        !Placeholder().IsMatch(value);

    private static bool IsDatabaseField(string text, int labelStart)
    {
        // A generic password assignment is accepted unless the last named service is a different service.
        int start = Math.Max(0, labelStart - 160);
        MatchCollection context = CredentialContext().Matches(text[start..labelStart]);
        return context.Count == 0 || context[^1].Groups["database"].Success;
    }

    [GeneratedRegex("""
        (?:(?<json>["'](?:密码|password|passwd|pwd)["'][ \t]*[:：][ \t]*)|(?:密码(?:(?:[ \t]*[:：=＝]|[ \t]*(?<prose>设置为|设置成|设为|等于|是|为|用))[ \t]*|(?<prose>[ \t]+)|(?=[0-9])))|(?:(?<![a-z0-9_])(?:password|passwd|pwd)(?![a-z0-9_])[ \t]*(?:(?:[:：=＝])[ \t]*|(?<prose>is)[ \t]+)))
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordLabel();

    [GeneratedRegex("""
        (?<database>数据库|(?<![a-z0-9])(?:sql(?:[ \t]+server)?|postgres(?:ql)?|mysql|mariadb|oracle|clickhouse|kingbase(?:es)?|database|db)(?![a-z0-9])|达梦|金仓)|(?:网页登录|网关(?:登录|管理员|账号|的)|系统管理员|证书(?:文件|的)?|签名密钥|模型(?:服务|的)|(?<![a-z0-9])(?:mqtt|smtp|ssh|sftp|ftp|opc[ \t]*ua|redis|gateway[ \t]+(?:login|account|admin)|certificate|pfx)(?![a-z0-9]))
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialContext();

    [GeneratedRegex("""
        ^(?:\[(?:redacted|已脱敏|已隐藏)\]|【(?:已脱敏|已隐藏)】|<[^<>]*>|%[a-z0-9_]+%|your[_-]?password|未提供|未知|不需要|已配置|见上文|同上|留空|为空)$
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    [GeneratedRegex("""
        ^(?:password|none|null|missing|unknown|not|same|already|wrong|invalid|required|optional|configured|provided|saved|encrypted|hidden|没有|不知道|不清楚|沿用|相同|不要.*|不用.*|是否.*|怎么.*|什么.*|原来的.*|之前的.*)$
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DescriptiveValue();
}
