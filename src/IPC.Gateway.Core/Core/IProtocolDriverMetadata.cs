using System.Collections.Generic;

namespace IPC.Plc.Communication.Core
{
    public interface IProtocolDriverMetadata
    {
        IList<PlcConnectionParameterDefinition> GetConnectionParameters();
        // Keys declare the supported tag types; values are example addresses for the editor.
        // Older plugins can omit this optional contract.
        IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>();
    }
}
