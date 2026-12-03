using System.Threading.Channels;
using IPC.EdgeGateway;

namespace IPC.Gateway.WebHost;

internal sealed class GatewayAiAlarmWorker(IServiceProvider services, ILogger<GatewayAiAlarmWorker> log)
    : BackgroundService, IGatewayRuleAlarmObserver
{
    private readonly Channel<GatewayAlarmRecord> _alarms = Channel.CreateBounded<GatewayAlarmRecord>(
        new BoundedChannelOptions(32) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });

    public void OnRuleAlarmRecorded(GatewayAlarmRecord record) => _alarms.Writer.TryWrite(record);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var record in _alarms.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                var evidence = GatewayAiEvidence.AlarmEvidence(record, fromJournal: false);
                await services.GetRequiredService<GatewayAiChat>()
                    .AnalyzeAlarmAsync(new AiAlarmEntry(evidence.SourceId, evidence.Title, evidence.Text, evidence.Timestamp!.Value), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not generate an AI summary for rule alarm {EventId}.", record.EventId);
            }
        }
    }
}
