using System;
using System.Text.Json;
using IPC.Plc.Communication.Core;

namespace IPC.Plc.Communication.ModbusTcp
{
    public sealed class ModbusDriverOptions
    {
        public int MaxBatchGapPoints { get; private set; } = 2;
        public ModbusDataFormat? DataFormat { get; private set; }
        public byte? UnitId { get; private set; }
        public int MaxReadRegisters { get; private set; } = NModbusMasterAdapter.MaxReadRegisters;
        public int MaxWriteRegisters { get; private set; } = NModbusMasterAdapter.MaxWriteRegisters;
        public int MaxReadBits { get; private set; } = NModbusMasterAdapter.MaxReadBits;
        public int MaxWriteBits { get; private set; } = NModbusMasterAdapter.MaxWriteBits;
        public bool UseMultipleRegisterWrite { get; private set; }

        public byte ResolveNetworkUnitId(int legacyRack) => UnitId ?? ResolveLegacySlaveId(legacyRack);

        // 网关的历史项目和连接 DTO 均用 Rack=0 表示未配置。显式 modbusUnitId=0 仍按原值发送。
        public static byte ResolveLegacySlaveId(int legacyRack) => ValidateSlaveId(legacyRack == 0 ? 1 : legacyRack);

        public static byte ValidateSlaveId(int station)
        {
            if (station < 1 || station > 247)
                throw new ArgumentOutOfRangeException(nameof(station), station,
                    "Modbus 站号必须为 1 到 247。TCP/UDP 的扩展 Unit ID 请使用 modbusUnitId 配置。");
            return (byte)station;
        }

        public ModbusDataFormat ResolveDataFormat(PlcWordOrder legacyWordOrder) =>
            DataFormat ?? (legacyWordOrder == PlcWordOrder.LowWordFirst ? ModbusDataFormat.CDAB : ModbusDataFormat.ABCD);

        public static ModbusDriverOptions Parse(string? json) => Parse(json, network: false);
        public static ModbusDriverOptions ParseNetwork(string? json) => Parse(json, network: true);

        private static ModbusDriverOptions Parse(string? json, bool network)
        {
            ModbusDriverOptions options = new ModbusDriverOptions();
            if (string.IsNullOrWhiteSpace(json))
                return options;

            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Modbus driver options must be a JSON object.");
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    switch (property.Name.ToLowerInvariant())
                    {
                        case "maxbatchgappoints":
                            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out int gap))
                                options.MaxBatchGapPoints = Math.Clamp(gap, 0, 64);
                            break;
                        case "modbusdataformat":
                            if (property.Value.ValueKind != JsonValueKind.String ||
                                !Enum.TryParse<ModbusDataFormat>(property.Value.GetString(), true, out var format) || !Enum.IsDefined(format))
                                throw new ArgumentException("Modbus data format must be ABCD, BADC, CDAB, or DCBA.");
                            options.DataFormat = format;
                            break;
                        case "modbusunitid" when network:
                            options.UnitId = property.Value.ValueKind == JsonValueKind.Null
                                ? null
                                : (byte)ReadInRange(property, 0, byte.MaxValue);
                            break;
                        case "modbusmaxreadregisters" when network:
                            options.MaxReadRegisters = ReadInRange(property, 1, NModbusMasterAdapter.MaxReadRegisters);
                            break;
                        case "modbusmaxwriteregisters" when network:
                            options.MaxWriteRegisters = ReadInRange(property, 1, NModbusMasterAdapter.MaxWriteRegisters);
                            break;
                        case "modbusmaxreadbits" when network:
                            options.MaxReadBits = ReadInRange(property, 1, NModbusMasterAdapter.MaxReadBits);
                            break;
                        case "modbusmaxwritebits" when network:
                            options.MaxWriteBits = ReadInRange(property, 1, NModbusMasterAdapter.MaxWriteBits);
                            break;
                        case "modbussingleregisterwritemode" when network:
                            var mode = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                            if (string.Equals(mode, "Multiple", StringComparison.OrdinalIgnoreCase))
                                options.UseMultipleRegisterWrite = true;
                            else if (string.Equals(mode, "Auto", StringComparison.OrdinalIgnoreCase))
                                options.UseMultipleRegisterWrite = false;
                            else
                                throw new ArgumentException("modbusSingleRegisterWriteMode must be Auto or Multiple.");
                            break;
                    }
                }
            }
            catch (JsonException error)
            {
                if (network)
                    throw new ArgumentException("Modbus driver options must be a valid JSON object.", nameof(json), error);
            }

            return options;
        }

        private static int ReadInRange(JsonProperty property, int min, int max)
        {
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out int value) &&
                value >= min && value <= max)
                return value;
            throw new ArgumentException($"{property.Name} must be an integer from {min} to {max}.");
        }
    }
}
