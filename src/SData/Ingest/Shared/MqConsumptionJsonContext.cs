using System.Text.Json.Serialization;

namespace SData.Ingest;

[JsonSerializable(typeof(MqConsumptionDiagnostics))]
internal sealed partial class MqConsumptionJsonContext : JsonSerializerContext
{
}
