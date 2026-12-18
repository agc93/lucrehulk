using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lucrehulk.Core.Contracts;

/// <summary>The JSON settings of the daemon API, shared by the server and clients: camelCase, enums as strings.</summary>
public static class LucrehulkJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return o;
    }
}
