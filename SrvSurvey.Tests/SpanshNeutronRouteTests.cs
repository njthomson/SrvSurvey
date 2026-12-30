using Newtonsoft.Json;
using SrvSurvey.net;
using Xunit;

namespace SrvSurvey.Tests;

public sealed class SpanshNeutronRouteTests
{
    private const string ObjectValuedSystemsJson = """
        {
          "job": "0783F814-FB38-11F1-A169-A443480C0427",
          "state": "completed",
          "status": "ok",
          "result": {
            "destination_system": {
              "id64": 3238296097059,
              "name": "Colonia",
              "x": -9530.5,
              "y": -1980.6,
              "z": 19808.7
            },
            "distance": 22185.2,
            "efficiency": 67,
            "job": "0783F814-FB38-11F1-A169-A443480C0427",
            "range": "45",
            "source_system": {
              "id64": 10477373803,
              "name": "Sol",
              "x": 0,
              "y": 0,
              "z": 0
            },
            "system_jumps": [
              {
                "distance_jumped": 0,
                "distance_left": 22185.2,
                "id64": 10477373803,
                "jumps": 0,
                "system": "Sol",
                "x": 0,
                "y": 0,
                "z": 0
              }
            ]
          }
        }
        """;

    [Fact]
    public void NeutronRoute_deserializes_object_valued_source_system()
    {
        var route = JsonConvert.DeserializeObject<Spansh.NeutronRoute>(ObjectValuedSystemsJson);

        Assert.NotNull(route);
        Assert.Equal("completed", route.state);
        Assert.Equal("ok", route.status);
        Assert.NotNull(route.result);
        Assert.Equal("Sol", route.result.source_system);
        Assert.Equal("Colonia", route.result.destination_system);
        Assert.Single(route.result.system_jumps);
        Assert.Equal("Sol", route.result.system_jumps[0].system);
    }

    [Fact]
    public void NeutronRoute_deserializes_string_valued_source_system()
    {
        const string legacyJson = """
            {
              "job": "0783F814-FB38-11F1-A169-A443480C0427",
              "state": "completed",
              "status": "ok",
              "result": {
                "destination_system": "Colonia",
                "distance": 22185.2,
                "efficiency": 67,
                "job": "0783F814-FB38-11F1-A169-A443480C0427",
                "range": "45",
                "source_system": "Sol",
                "system_jumps": []
              }
            }
            """;

        var route = JsonConvert.DeserializeObject<Spansh.NeutronRoute>(legacyJson);

        Assert.NotNull(route);
        Assert.Equal("Sol", route.result.source_system);
        Assert.Equal("Colonia", route.result.destination_system);
    }
}