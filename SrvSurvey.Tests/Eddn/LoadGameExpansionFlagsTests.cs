using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SrvSurvey.game;
using SrvSurvey.net;
using Xunit;

namespace SrvSurvey.Tests.Eddn;

public sealed class LoadGameExpansionFlagsTests
{
    [Fact]
    public void MissingExpansionFlagsRemainUnknown()
    {
        var loadGame = JsonConvert.DeserializeObject<LoadGame>(
            """{"event":"LoadGame","Commander":"Test"}""");

        Assert.NotNull(loadGame);
        Assert.Null(loadGame.Horizons);
        Assert.Null(loadGame.Odyssey);
    }

    [Fact]
    public void ExplicitExpansionFlagsPreserveTheirBooleanValues()
    {
        var loadGame = JsonConvert.DeserializeObject<LoadGame>(
            """{"event":"LoadGame","Horizons":false,"Odyssey":true}""");

        Assert.NotNull(loadGame);
        Assert.False(loadGame.Horizons);
        Assert.True(loadGame.Odyssey);
    }

    [Fact]
    public void JournalFileExpansionPropertiesRemainNonNullableBooleans()
    {
        Assert.Equal(typeof(bool), typeof(JournalFile).GetProperty(nameof(JournalFile.isGameHorizons))!.PropertyType);
        Assert.Equal(typeof(bool), typeof(JournalFile).GetProperty(nameof(JournalFile.isGameOdyssey))!.PropertyType);
    }

    [Fact]
    public void JournalFileParseEntryPreservesRawJsonWhenTypedHydrationOverflows()
    {
        Exception? recordedError = null;
        var (entry, raw) = JournalFile.parseEntry(
            () => JObject.Parse(
                """
                {"timestamp":"2026-07-28T12:00:00Z","event":"Docked","StarSystem":"Test A","SystemAddress":123,"StationName":"No Market Port","MarketID":18446744073709551615}
                """),
            ex => recordedError = ex);

        Assert.Null(entry);
        Assert.NotNull(recordedError);
        Assert.NotNull(raw);
        Assert.Equal("Docked", raw!.Value<string>("event"));

        var context = new EddnMessageContext(
            new EddnLocationContext("Test A", 123, [1.5, -2, 3]),
            horizons: true,
            odyssey: true);
        Assert.True(EddnMessageSanitizer.tryBuildJournal(raw, context, out var prepared, out var reason), reason);
        Assert.Contains("18446744073709551615", prepared!.message.ToString(Formatting.None));

        var (badEntry, badRaw) = JournalFile.parseEntry(
            () => throw new JsonReaderException("malformed"),
            _ => { });
        Assert.Null(badEntry);
        Assert.Null(badRaw);
    }
}
