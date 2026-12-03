using System.Text.Json;
using IPC.Gateway.WebHost;

if (args is not ["xlsx"])
{
    Console.Error.WriteLine("The Excel plugin expects one argument: xlsx.");
    return 2;
}

try
{
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    var document = await JsonSerializer.DeserializeAsync<AiFileDocument>(Console.OpenStandardInput(), options);
    if (document is null) throw new InvalidDataException("The Excel workbook description is missing.");
    using var output = Console.OpenStandardOutput();
    GatewayAiFileRenderer.Render("xlsx", document, output, CancellationToken.None);
    return 0;
}
catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

namespace IPC.Gateway.WebHost
{
    internal static partial class GatewayAiFileRenderer
    {
        private static void WriteChartImage(AiFileDocument document, Stream output, CancellationToken ct) =>
            throw new NotSupportedException("This document plugin only generates Excel workbooks.");
    }
}
