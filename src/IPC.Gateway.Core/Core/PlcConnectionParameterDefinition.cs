using System.Collections.Generic;

namespace IPC.Plc.Communication.Core
{
    public sealed class PlcConnectionParameterDefinition
    {
        public PlcConnectionParameterDefinition()
        {
            Key = string.Empty;
            Label = string.Empty;
            ParameterType = "text";
            Group = string.Empty;
            DefaultValue = string.Empty;
            Placeholder = string.Empty;
            HelpText = string.Empty;
            Unit = string.Empty;
            Options = new List<string>();
        }

        public string Key { get; set; }
        public string Label { get; set; }
        public string ParameterType { get; set; }
        public string Group { get; set; }
        public string DefaultValue { get; set; }
        public string Placeholder { get; set; }
        public string HelpText { get; set; }
        public string Unit { get; set; }
        public bool Required { get; set; }
        public bool Secret { get; set; }
        public bool Advanced { get; set; }
        public bool ReadOnly { get; set; }
        public double? Min { get; set; }
        public double? Max { get; set; }
        public int? UdpDefaultPort { get; set; }
        public IList<string> Options { get; set; }
    }
}
