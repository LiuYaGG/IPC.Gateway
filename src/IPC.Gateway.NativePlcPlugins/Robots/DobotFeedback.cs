using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Robots;

public sealed class DobotFeedbackDriver() : DobotFeedbackProfile(false);
public sealed class DobotFeedbackV3Driver() : DobotFeedbackProfile(true);

public abstract class DobotFeedbackProfile(bool v3) : RobotDriver(v3 ? "native.dobot-feedback-v3" : "native.dobot-feedback",
    v3 ? "Dobot CR/Nova V3 real-time feedback" : "Dobot V4 real-time feedback", 30004, NetworkTransport.Tcp, snapshots: true)
{
    internal bool V3 => v3;
    internal sealed record Field(int Position, PlcDataType Type, int Count = 1);
    internal readonly Dictionary<string, Field> Fields = Catalog(v3);
    private static Dictionary<string, Field> Catalog(bool v3)
    {
        var fields = new Dictionary<string, Field>
        {
            ["DigitalInputs"] = new(8, PlcDataType.UInt64),
            ["DigitalOutputs"] = new(16, PlcDataType.UInt64),
            ["RobotMode"] = new(24, PlcDataType.UInt64),
            ["TimeStamp"] = new(32, PlcDataType.UInt64),
            ["SpeedScaling"] = new(64, PlcDataType.Double),
            ["VRobot"] = new(88, PlcDataType.Double),
            ["IRobot"] = new(96, PlcDataType.Double),
            ["HandType"] = new(1008, PlcDataType.Int8, 4),
            ["MActual"] = new(1120, PlcDataType.Double, 6),
            ["UserValue"] = new(1200, PlcDataType.Double, 6),
            ["ToolValue"] = new(1248, PlcDataType.Double, 6),
            ["SixForceValue"] = new(1304, PlcDataType.Double, 6),
            ["TargetQuaternion"] = new(1352, PlcDataType.Double, 4),
            ["ActualQuaternion"] = new(1384, PlcDataType.Double, 4)
        };
        void Sequence(int first, PlcDataType type, params string[] names)
        {
            int step = PlcDataTypeHelper.GetElementSize(type);
            for (int i = 0; i < names.Length; i++) fields.Add(names[i], new(first + i * step, type));
        }
        Sequence(1012, PlcDataType.Int8, "User", "Tool", "RunQueuedCmd", "PauseCmdFlag", "VelocityRatio", "AccelerationRatio");
        Sequence(1019, PlcDataType.Int8, "XYZVelocityRatio", "RVelocityRatio", "XYZAccelerationRatio", "RAccelerationRatio");
        Sequence(1025, PlcDataType.Int8, "BrakeStatus", "EnableStatus", "DragStatus", "RunningStatus", "ErrorStatus", "JogStatus", "RobotType", "DragButtonSignal", "EnableButtonSignal", "RecordButtonSignal", "ReappearButtonSignal", "JawButtonSignal", "SixForceOnline");
        Sequence(1168, PlcDataType.Double, "Load", "CenterX", "CenterY", "CenterZ");
        if (v3)
        {
            Sequence(72, PlcDataType.Double, "LinearMomentumNorm", "VMain");
            fields.Add("ToolAccelerometerValues", new(120, PlcDataType.Double, 3));
            fields.Add("ElbowPosition", new(144, PlcDataType.Double, 3));
            fields.Add("ElbowVelocity", new(168, PlcDataType.Double, 3));
            fields.Add("JerkRatio", new(1018, PlcDataType.Int8));
            Sequence(1023, PlcDataType.Int8, "XYZJerkRatio", "RJerkRatio");
            fields.Add("TraceIndex", new(1296, PlcDataType.Double));
        }
        else
        {
            fields.Add("RunTime", new(40, PlcDataType.UInt64));
            fields.Add("ProgramState", new(104, PlcDataType.Double));
            Sequence(112, PlcDataType.UInt16, "SafetyOIn", "SafetyOOut");
            Sequence(1038, PlcDataType.Int8, "CollisionState", "ArmApproachState", "J4ApproachState", "J5ApproachState", "J6ApproachState");
            fields.Add("VibrationDisZ", new(1104, PlcDataType.Double));
            fields.Add("CurrentCommandId", new(1112, PlcDataType.UInt64));
            Sequence(1416, PlcDataType.UInt16, "AutoManualMode", "ExportStatus");
            fields.Add("SafetyState", new(1420, PlcDataType.Int8));
        }
        string[] vectors = ["QTarget","QDTarget","QDDTarget","ITarget","MTarget","QActual","QDActual","IActual","ActualTCPForce",
            "ToolVectorActual","TCPSpeedActual","TCPForce","ToolVectorTarget","TCPSpeedTarget","MotorTemperatures","JointModes","VActual"];
        for (int i = 0; i < vectors.Length; i++) fields.Add(vectors[i], new(192 + 48 * i, PlcDataType.Double, 6));
        return fields;
    }
    public override IPlcClient CreateClient(PlcConnectionOptions o) => new DobotFeedSession(o, this);
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples()
    {
        var examples = new Dictionary<PlcDataType, string>
        {
            [PlcDataType.UInt64] = "RobotMode",
            [PlcDataType.Double] = "SpeedScaling",
            [PlcDataType.DoubleArray] = "QActual",
            [PlcDataType.Int8] = "RunningStatus",
            [PlcDataType.Int8Array] = "HandType"
        };
        if (!v3) examples.Add(PlcDataType.UInt16, "SafetyOIn");
        return examples;
    }
    internal override void Check(PlcConnectionOptions o, string a, PlcDataType t, int n, int offset)
    {
        if (!Fields.TryGetValue(a, out var f) || offset < 0 || n < 1 || (long)n + offset > f.Count ||
            !(t == f.Type && n == 1 || f.Count > 1 && (t == PlcDataType.DoubleArray && f.Type == PlcDataType.Double || t == PlcDataType.Int8Array && f.Type == PlcDataType.Int8)))
            throw new PlcTagException("Dobot 反馈字段、数据类型或元素范围无效。");
    }
}
internal sealed class DobotFeedSession(PlcConnectionOptions o, DobotFeedbackProfile driver) : RobotSnapshotSession<byte[]>(o, driver)
{
    private sealed class Snapshot
    {
        internal volatile byte[]? Frame;
        internal volatile Exception? Failure;
        internal long Arrival;
    }
    private TcpClient? socket;
    private Snapshot snapshot = new();
    protected override async ValueTask Open(CancellationToken ct)
    {
        socket = await OpenTcp(Options, ct);
        var stream = socket.GetStream();
        snapshot = new Snapshot { Frame = await Receive(stream, ct), Arrival = Stopwatch.GetTimestamp() };
        PlcDiagnosticTrace.Record("RX", snapshot.Frame);
        _ = Consume(stream, snapshot);
    }
    private async ValueTask<byte[]> Receive(NetworkStream s, CancellationToken ct)
    {
        byte[] frame = new byte[1440];
        await s.ReadExactlyAsync(frame, ct);
        ulong size = driver.V3 ? BinaryPrimitives.ReadUInt64LittleEndian(frame) : BinaryPrimitives.ReadUInt16LittleEndian(frame);
        if (size != 1440 || BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(48)) != 0x0123456789ABCDEFUL)
            throw new InvalidDataException("Dobot feedback size or sentinel is invalid; check controller protocol version.");
        return frame;
    }
    private async Task Consume(NetworkStream stream, Snapshot current)
    {
        try
        {
            while (true)
            {
                current.Frame = await Receive(stream, CancellationToken.None);
                Interlocked.Exchange(ref current.Arrival, Stopwatch.GetTimestamp());
            }
        }
        catch (Exception e) { current.Failure = e; }
    }
    protected override void Close() { socket?.Dispose(); socket = null; }
    protected override byte[] Capture()
    {
        if (snapshot.Failure is { } error) throw new IOException("Dobot feedback ended.", error);
        if (Stopwatch.GetElapsedTime(Interlocked.Read(ref snapshot.Arrival)).TotalMilliseconds > Options.TimeoutMilliseconds)
            throw new IOException("Dobot feedback is stale.");
        return snapshot.Frame!;
    }
    protected override object Decode(byte[] frame, string a, PlcDataType t, int n, int offset)
    {
        var f = driver.Fields[a];
        return LittleEndianPlcValue.Decode(t, n, frame.AsSpan(f.Position + offset * PlcDataTypeHelper.GetElementSize(t))).Value;
    }
}
