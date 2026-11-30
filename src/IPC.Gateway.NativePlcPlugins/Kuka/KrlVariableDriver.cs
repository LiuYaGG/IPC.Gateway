using System.Text.RegularExpressions;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Kuka;

public sealed class KukaVarProxyDriver() : KrlVariableDriver("native.kuka-varproxy", "KUKA KRL / KukavarProxy", false);
public sealed class C3BridgeDriver() : KrlVariableDriver("native.kuka-c3", "KUKA KRL / C3 Bridge 1.2+", true);

public abstract partial class KrlVariableDriver(string id, string label, bool unicode) : NativeProtocolDriver(id, label, 7000)
{
    protected override NativeTcpClient CreateTcpClient(PlcConnectionOptions options) => new KrlVariableClient(options, unicode);
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>
    {
        [PlcDataType.Bool] = "$IN[1]", [PlcDataType.Int32] = "PART_COUNT",
        [PlcDataType.Float] = "$AXIS_ACT.A1", [PlcDataType.String] = "$POS_ACT"
    };
    public override PlcClientCapabilities GetCapabilities()
    {
        var result = base.GetCapabilities();
        result.SupportsBatchRead = unicode;
        result.MaxBatchItems = unicode ? 32 : 1;
        result.PreferredReadMode = unicode ? PlcPreferredReadMode.Batch : PlcPreferredReadMode.Single;
        return result;
    }
    [GeneratedRegex(@"^[$@]?[A-Za-z_][A-Za-z0-9_]*(?:\[[0-9]+(?:,[0-9]+)*\]|\.[A-Za-z_][A-Za-z0-9_]*)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
    internal static bool Valid(string? address, PlcDataType type, int count, int offset) =>
        address is { Length: > 0 and <= 256 } && NamePattern().IsMatch(address) && offset == 0 &&
        (type == PlcDataType.String ? count >= 1 : count == 1 && type is PlcDataType.Bool or PlcDataType.Int32 or PlcDataType.Float);
    public override PlcTagValidationResult ValidateTag(PlcConnectionOptions options, string address, PlcDataType type, int count, int offset) =>
        Valid(address, type, count, offset) ? PlcTagValidationResult.Valid(address) :
        PlcTagValidationResult.Invalid(address, "请填写 KRL 变量、常量索引数组元素或结构成员，并选择对应标量类型。");
}
