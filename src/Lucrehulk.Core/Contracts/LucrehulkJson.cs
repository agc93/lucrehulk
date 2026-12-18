using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lucrehulk.Core.Contracts;

/// <summary>The JSON settings of the daemon API, shared by the server and clients: camelCase, enums as strings.</summary>
public static class LucrehulkJson
{
    public static JsonSerializerOptions Options { get; } = Create(JsonUnmappedMemberHandling.Disallow);

    /// <summary>
    /// The same settings as <see cref="Options"/> but ignoring unknown members, for clients, so that a newer
    /// daemon does not break an older client.
    /// </summary>
    public static JsonSerializerOptions LenientOptions { get; } = Create(JsonUnmappedMemberHandling.Skip);

    private static JsonSerializerOptions Create(JsonUnmappedMemberHandling unmapped = JsonUnmappedMemberHandling.Disallow)
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = unmapped,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return o;
    }
}
