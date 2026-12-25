using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Kiota.Abstractions.Serialization;
using Microsoft.Kiota.Serialization.Json;
namespace ImmichFrame.Core.Tests.Logic.Pool;

public static class FixtureHelpers
{
    // v3 changed asset/album/person ids from string to Guid. Tests still want
    // readable, stable ids (e.g. "p1_0") for arranging mocks and asserting
    // membership, so we deterministically derive a Guid from a seed string:
    // the same seed always maps to the same Guid.
    public static Guid GuidFor(string seed) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes(seed)));

    // Discards everything: a console LoggerFactory made here for every test was never disposed, and
    // left its logging thread running behind each one, for output that no test reads.
    public static ILogger<T> TestLogger<T>() => NullLogger<T>.Instance;

    // A search as it is sent to Immich. Written by Kiota's writer itself: its KiotaJsonSerializer finds
    // the writer in a static registry, which stays empty until something in the process builds a client.
    public static string SentJson(IParsable search)
    {
        using var writer = new JsonSerializationWriter();
        writer.WriteObjectValue(null, search);
        using var json = new StreamReader(writer.GetSerializedContent());
        return json.ReadToEnd();
    }
}