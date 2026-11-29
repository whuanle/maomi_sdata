using System.Text.Json;
using System.Text.Json.Serialization;
using SData.Infra.Configuration;

namespace SData.Ingest.Consumers;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(MqInstanceOptions))]
internal sealed partial class MqInstanceFingerprintJsonContext : JsonSerializerContext
{
}
