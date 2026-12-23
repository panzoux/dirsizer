using System.Text.Json.Serialization;

namespace DirSizer.Agent;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Response))]
[JsonSerializable(typeof(ResponseItem))]
[JsonSerializable(typeof(WorkerReply))]
[JsonSerializable(typeof(UsageResponse))]
internal sealed partial class AgentJsonContext : JsonSerializerContext
{
}
