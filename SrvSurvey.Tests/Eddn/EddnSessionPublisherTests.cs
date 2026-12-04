using Newtonsoft.Json.Linq;
using SrvSurvey.game;
using SrvSurvey.net;
using System.Reflection;
using Xunit;

namespace SrvSurvey.Tests.Eddn;

public sealed class EddnSessionPublisherTests
{
    private static CancellationToken ct => TestContext.Current.CancellationToken;

    [Fact]
    public void MainOwnsTheApplicationLifetimeEddnService()
    {
        var staticEddnFields = typeof(Game)
            .GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(field => field.FieldType == typeof(EDDN));
        var instanceEddnFields = typeof(Game)
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(field => field.FieldType == typeof(EDDN));
        var mainEddnFields = typeof(Main)
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(field => field.FieldType == typeof(EDDN));

        Assert.Empty(staticEddnFields);
        Assert.Empty(instanceEddnFields);
        Assert.Single(mainEddnFields);
    }

    [Fact]
    public void SignalBatchKeepsItsSourceSystemWhenJumpFlushesIt()
    {
        var sink = new RecordingSink();
        using var session = createSession(sink, "Commander A", location("System A", 123));

        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-08-22T12:00:00Z","event":"FSSSignalDiscovered","SystemAddress":123,"SignalName":"$MULTIPLAYER_SCENARIO42_TITLE;","SignalType":"FleetCarrier"}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-08-22T12:00:01Z","event":"FSDJump","StarSystem":"System B","SystemAddress":456,"StarPos":[4,5,6]}
            """));

        Assert.Equal(2, sink.messages.Count);
        var signals = sink.messages[0].prepared.message;
        Assert.Equal("FSSSignalDiscovered", signals.Value<string>("event"));
        Assert.Equal("System A", signals.Value<string>("StarSystem"));
        Assert.Equal(123, signals.Value<long>("SystemAddress"));
        Assert.Equal([1d, 2d, 3d], signals["StarPos"]!.Values<double>());

        var jump = sink.messages[1].prepared.message;
        Assert.Equal("System B", jump.Value<string>("StarSystem"));
        Assert.Equal(456, jump.Value<long>("SystemAddress"));
    }

    [Fact]
    public void ArrivalFssSignalsWrittenBeforeFsdJumpResolveWhenJumpArrives()
    {
        var sink = new RecordingSink();
        using var session = createSession(sink, "Commander A", location("System A", 123));

        // Departure signal for System A, then destination signal for System B before FSDJump.
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:00Z","event":"FSSSignalDiscovered","SystemAddress":123,"SignalName":"Departure Signal","SignalType":"FleetCarrier"}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:01Z","event":"FSSSignalDiscovered","SystemAddress":456,"SignalName":"Arrival Signal","SignalType":"FleetCarrier"}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:02Z","event":"Music","MusicTrack":"Exploration"}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:03Z","event":"FSDJump","StarSystem":"System B","SystemAddress":456,"StarPos":[7,8,9]}
            """));

        Assert.Equal(3, sink.messages.Count);

        var departure = sink.messages[0].prepared.message;
        Assert.Equal("System A", departure.Value<string>("StarSystem"));
        Assert.Equal(123, departure.Value<long>("SystemAddress"));

        var arrival = sink.messages[1].prepared.message;
        Assert.Equal("FSSSignalDiscovered", arrival.Value<string>("event"));
        Assert.Equal("System B", arrival.Value<string>("StarSystem"));
        Assert.Equal(456, arrival.Value<long>("SystemAddress"));
        Assert.Equal([7d, 8d, 9d], arrival["StarPos"]!.Values<double>());
        Assert.Equal("Arrival Signal", arrival["signals"]![0]!["SignalName"]!.Value<string>());

        var jump = sink.messages[2].prepared.message;
        Assert.Equal("FSDJump", jump.Value<string>("event"));
        Assert.Equal("System B", jump.Value<string>("StarSystem"));
    }

    [Fact]
    public async Task MultiClientStartingDuringCompanionReadBlocksNavRoutePublication()
    {
        var sink = new RecordingSink();
        var readerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new EddnSessionPublisher(
            sink,
            header("Commander A"),
            Path.GetTempPath(),
            location("System A", 123),
            initialHorizons: true,
            initialOdyssey: true,
            log: _ => { },
            companionReader: async (_, _, cancellationToken) =>
            {
                readerStarted.TrySetResult();
                await releaseReader.Task.WaitAsync(cancellationToken);
                return new EddnCompanionReadResult(
                    JObject.Parse("""{"timestamp":"2026-11-10T12:00:05Z","event":"NavRoute","Route":[{"StarSystem":"System A","SystemAddress":123,"StarPos":[1,2,3],"StarClass":"K"}]}"""),
                    null);
            });

        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:00Z","event":"NavRoute"}
            """));
        await readerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        // Simulate a second Elite client starting before the companion read completes.
        sink.attributionSafe = false;
        releaseReader.TrySetResult();
        await session.waitForCompanionReadsAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);

        Assert.Empty(sink.messages);
    }

    [Fact]
    public void DockedDoesNotAddBodyFieldsEvenWhenApproachingAPlanetAndLeaveBodyClearsTrackedBody()
    {
        var sink = new RecordingSink();
        using var session = createSession(sink, "Commander A", location("System A", 123));

        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:01Z","event":"ApproachBody","StarSystem":"System A","SystemAddress":123,"Body":"System A 1","BodyID":4}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:02Z","event":"Docked","StarSystem":"System A","SystemAddress":123,"MarketID":128000111,"StationName":"Test Port","StationType":"Coriolis"}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:03Z","event":"LeaveBody","Body":"System A 1","BodyID":4}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:04Z","event":"CodexEntry","System":"System A","SystemAddress":123,"EntryID":10,"Name":"$Codex_Entry_Name;","Region":"$Codex_RegionName_18;","Category":"$Codex_Category_Biology;"}
            """));

        Assert.Equal(2, sink.messages.Count);
        var docked = sink.messages[0].prepared.message;
        Assert.Equal("Test Port", docked.Value<string>("StationName"));
        Assert.Null(docked["Body"]);
        Assert.Null(docked["BodyType"]);

        var codex = sink.messages[1].prepared.message;
        Assert.Null(codex["BodyName"]);
        Assert.Null(codex["BodyID"]);
    }

    [Fact]
    public async Task FileheaderAndLoadGameRefreshGameVersionBuildAndFlagsWithoutLeakingPriorFileState()
    {
        var sink = new RecordingSink();
        using var session = new EddnSessionPublisher(
            sink,
            new UploadPayloadHeader("Commander A", "4.0.0.1809", "r305363/r0 ", "2.0.95.0"),
            Path.GetTempPath(),
            location("Old System", 111),
            initialHorizons: true,
            initialOdyssey: true,
            log: _ => { },
            companionReader: (_, _, _) => Task.FromResult(new EddnCompanionReadResult(
                JObject.Parse(
                    """
                    {"timestamp":"2026-11-08T12:00:10Z","event":"Outfitting","MarketID":3228342528,"StationName":"New Port","StarSystem":"New System","Horizons":true,"Items":[{"Name":"hpt_beamlaser_fixed_small"}]}
                    """),
                null)));

        // Signal collected under the old 2024 version must flush with that old version when Fileheader arrives.
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2024-10-08T12:00:00Z","event":"FSSSignalDiscovered","SystemAddress":111,"SignalName":"Old Signal","SignalType":"FleetCarrier"}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:00Z","event":"Fileheader","part":1,"Odyssey":true,"gameversion":"4.4.2.1","build":"r335000/r0 "}
            """));

        // Before LoadGame, expansion flags are unknown: omit them rather than sending false, and skip journal/1.
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:01Z","event":"DockingGranted","MarketID":3228342528,"StationName":"New Port","LandingPad":1}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:02Z","event":"Location","StarSystem":"New System","SystemAddress":222,"StarPos":[4,5,6]}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:03Z","event":"Outfitting","MarketID":3228342528}
            """));
        await session.waitForCompanionReadsAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);

        // LoadGame establishes the new session's flags and version.
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:04Z","event":"LoadGame","Commander":"Commander A","Horizons":true,"Odyssey":true,"gameversion":"4.4.2.1","build":"r335000/r0 "}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:05Z","event":"Location","StarSystem":"New System","SystemAddress":222,"StarPos":[4,5,6]}
            """));
        // Continuation Fileheader (part: 2, same gameversion) preserves active flags and location.
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:06Z","event":"Fileheader","part":2,"Odyssey":true,"gameversion":"4.4.2.1","build":"r335000/r0 "}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:07Z","event":"Docked","StarSystem":"New System","SystemAddress":222,"MarketID":3228342528,"StationName":"New Port"}
            """));

        // LoadGame changing gameversion without build must not retain the old build, and legacy version omits odyssey.
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:08Z","event":"LoadGame","Commander":"Commander A","Horizons":true,"Odyssey":false,"gameversion":"3.8.0.2100"}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:09Z","event":"FSDJump","StarSystem":"Legacy System","SystemAddress":333,"StarPos":[7,8,9]}
            """));

        Assert.Equal(6, sink.messages.Count);

        // 0: Flushed signal batch keeps the old 4.0.0.1809 header.
        Assert.Equal("FSSSignalDiscovered", sink.messages[0].prepared.eventName);
        Assert.Equal("4.0.0.1809", sink.messages[0].header.gameversion);
        Assert.Equal("r305363/r0 ", sink.messages[0].header.gamebuild);

        // 1: DockingGranted after Fileheader but before LoadGame uses 4.4.2.1 and omits unknown flags.
        Assert.Equal("DockingGranted", sink.messages[1].prepared.eventName);
        Assert.Equal("4.4.2.1", sink.messages[1].header.gameversion);
        Assert.Equal("r335000/r0 ", sink.messages[1].header.gamebuild);
        Assert.Null(sink.messages[1].prepared.message["horizons"]);
        Assert.Null(sink.messages[1].prepared.message["odyssey"]);

        // 2: Outfitting before LoadGame uses 4.4.2.1, takes Horizons from file, and omits unknown odyssey.
        Assert.Equal("Outfitting", sink.messages[2].prepared.eventName);
        Assert.Equal("4.4.2.1", sink.messages[2].header.gameversion);
        Assert.True(sink.messages[2].prepared.message.Value<bool>("horizons"));
        Assert.Null(sink.messages[2].prepared.message["odyssey"]);

        // 3: Location after LoadGame carries 4.4.2.1 and both true flags.
        Assert.Equal("Location", sink.messages[3].prepared.eventName);
        Assert.Equal("4.4.2.1", sink.messages[3].header.gameversion);
        Assert.True(sink.messages[3].prepared.message.Value<bool>("horizons"));
        Assert.True(sink.messages[3].prepared.message.Value<bool>("odyssey"));

        // 4: Docked after part:2 continuation Fileheader keeps flags/location and has no injected Body/BodyType.
        Assert.Equal("Docked", sink.messages[4].prepared.eventName);
        Assert.Equal("4.4.2.1", sink.messages[4].header.gameversion);
        Assert.True(sink.messages[4].prepared.message.Value<bool>("horizons"));
        Assert.True(sink.messages[4].prepared.message.Value<bool>("odyssey"));
        Assert.Null(sink.messages[4].prepared.message["Body"]);
        Assert.Null(sink.messages[4].prepared.message["BodyType"]);

        // 5: Legacy LoadGame without build clears old gamebuild and omits odyssey.
        Assert.Equal("FSDJump", sink.messages[5].prepared.eventName);
        Assert.Equal("3.8.0.2100", sink.messages[5].header.gameversion);
        Assert.Equal(string.Empty, sink.messages[5].header.gamebuild);
        Assert.True(sink.messages[5].prepared.message.Value<bool>("horizons"));
        Assert.Null(sink.messages[5].prepared.message["odyssey"]);
    }

    [Fact]
    public void FileheaderReportingBetaClientStopsTheActiveSession()
    {
        var sink = new RecordingSink();
        var logs = new List<string>();
        using var session = createSession(sink, "Commander A", location("System A", 123), logs.Add);

        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:00Z","event":"Fileheader","part":1,"Odyssey":true,"gameversion":"4.5.0.0 Beta","build":"r340000/r0 "}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-08T12:00:01Z","event":"LoadGame","Commander":"Commander A","Horizons":true,"Odyssey":true,"gameversion":"4.4.2.1","build":"r335000/r0 "}
            """));
        session.onJournalEntry(jump("System A", 123));

        Assert.Empty(sink.messages);
        Assert.Contains(logs, line => line.Contains("beta/alpha", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TemporaryOperationsLocationStillUpdatesSystemContextForSubsequentScans()
    {
        var sink = new RecordingSink();
        var logs = new List<string>();
        using var session = createSession(sink, "Commander A", location("System A", 123), logs.Add);

        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:01Z","event":"Location","StarSystem":"System B","SystemAddress":456,"StarPos":[7,8,9],"MarketID":127000512,"StationName":"$Operations_Runner_Name;","Docked":true}
            """));
        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:02Z","event":"Scan","StarSystem":"System B","SystemAddress":456,"BodyName":"System B 1","BodyID":4}
            """));

        var scan = Assert.Single(sink.messages).prepared.message;
        Assert.Equal("Scan", scan.Value<string>("event"));
        Assert.Equal("System B", scan.Value<string>("StarSystem"));
        Assert.Equal([7d, 8d, 9d], scan["StarPos"]!.Values<double>());
    }

    [Fact]
    public void LiveScanOrganicPublishesLogWithMatchingStatusAndSilentlySkipsAnalyse()
    {
        var sink = new RecordingSink();
        var logs = new List<string>();
        using var session = createSession(sink, "Commander A", location("System A", 123), logs.Add);

        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:01Z","event":"ApproachBody","Body":"System A 1","BodyID":4}
            """));
        var status = new EddnStatusSnapshot(
            DateTimeOffset.Parse("2026-11-10T12:00:02Z"),
            "System A 1",
            hasLatLong: true,
            latitude: 12.5,
            longitude: -43.25);
        session.onJournalEntry(
            JObject.Parse(
                """
                {"timestamp":"2026-11-10T12:00:02Z","event":"ScanOrganic","ScanType":"Log","Genus":"$Genus_Name;","Species":"$Species_Name;","SystemAddress":123,"Body":4}
                """),
            status);
        session.onJournalEntry(
            JObject.Parse(
                """
                {"timestamp":"2026-11-10T12:00:03Z","event":"ScanOrganic","ScanType":"Analyse","Genus":"$Genus_Name;","Species":"$Species_Name;","SystemAddress":123,"Body":4}
                """),
            status);

        Assert.Empty(logs);
        var organic = Assert.Single(sink.messages).prepared;
        Assert.Equal("https://eddn.edcd.io/schemas/scanorganic/1", organic.schemaRef);
        Assert.Equal(12.5, organic.message.Value<double>("Latitude"));
        Assert.Equal(-43.25, organic.message.Value<double>("Longitude"));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "System B 1")]
    public void CodexAfterJumpUsesOnlyStatusFromPostArrivalEventTime(bool freshStatus, string? expectedBody)
    {
        var sink = new RecordingSink();
        using var session = createSession(sink, "Commander A", location("System A", 123));

        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:03Z","event":"FSDJump","StarSystem":"System B","SystemAddress":456,"StarPos":[7,8,9]}
            """));
        var status = new EddnStatusSnapshot(
            DateTimeOffset.Parse(freshStatus ? "2026-11-10T12:00:04Z" : "2026-11-10T12:00:01Z"),
            freshStatus ? "System B 1" : "System A 1",
            hasLatLong: false,
            latitude: 0,
            longitude: 0);
        session.onJournalEntry(
            JObject.Parse(
                """
                {"timestamp":"2026-11-10T12:00:04Z","event":"CodexEntry","System":"System B","SystemAddress":456,"EntryID":10,"Name":"$Codex_Entry_Name;","Region":"$Codex_RegionName_18;","Category":"$Codex_Category_Biology;","SubCategory":"$Codex_SubCategory_Organic_Structures;"}
                """),
            status);

        Assert.Equal(2, sink.messages.Count);
        Assert.Equal(expectedBody, sink.messages[1].prepared.message.Value<string>("BodyName"));
    }

    [Fact]
    public void QueuedHeadersRemainBoundToTheirCommanderSession()
    {
        var sink = new RecordingSink();
        using (var first = createSession(sink, "Commander A", location("System A", 123)))
        {
            first.onJournalEntry(JObject.Parse("""{"timestamp":"2026-08-22T11:59:00Z","event":"LoadGame","Commander":"commander a","Horizons":true,"Odyssey":true}"""));
            first.onJournalEntry(jump("System A", 123));
        }

        using (var second = createSession(sink, "Commander B", location("System B", 456)))
        {
            second.onJournalEntry(jump("System B", 456));
        }

        Assert.Equal(
            [EddnTransport.createUploaderId("Commander A"), EddnTransport.createUploaderId("Commander B")],
            sink.messages.Select(item => item.header.uploaderID));
        Assert.DoesNotContain(
            sink.messages,
            item => item.header.uploaderID.Contains("Commander", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DifferentLoadGameCommanderStopsTheOldSession()
    {
        var sink = new RecordingSink();
        var logs = new List<string>();
        using var session = createSession(
            sink,
            "Commander A",
            location("System A", 123),
            logs.Add);

        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-08-22T12:00:00Z","event":"LoadGame","Commander":"Commander B"}
            """));
        session.onJournalEntry(jump("System A", 123));

        Assert.Empty(sink.messages);
        Assert.Contains(logs, line => line.Contains(
            "a new Game session must capture the new Commander",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task RuntimeGenerationChangeDuringCompanionReadRejectsStaleDataWithoutLogSpam()
    {
        var sink = new RecordingSink();
        var logs = new List<string>();
        var readerStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReader = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new EddnSessionPublisher(
            sink,
            header("Commander A"),
            Path.GetTempPath(),
            location("System A", 123),
            initialHorizons: true,
            initialOdyssey: true,
            log: logs.Add,
            companionReader: async (_, _, cancellationToken) =>
            {
                readerStarted.TrySetResult();
                await releaseReader.Task.WaitAsync(cancellationToken);
                return new EddnCompanionReadResult(
                    JObject.Parse(
                        """
                        {"timestamp":"2026-08-22T12:00:00Z","event":"NavRoute","Route":[{"StarSystem":"System A","SystemAddress":123,"StarPos":[1,2,3],"StarClass":"K"}]}
                        """),
                    null);
            });

        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-08-22T12:00:00Z","event":"NavRoute"}
            """));
        await readerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        sink.invalidate();
        releaseReader.TrySetResult();
        await session.waitForCompanionReadsAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);

        Assert.Empty(sink.messages);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task AsyncRejectionReleasesReservedCompanionSignatureSoRetryCanPublish()
    {
        var sink = new RecordingSink();
        var marketJson =
            """
            {"timestamp":"2026-11-10T12:00:00Z","event":"Market","MarketID":3228342528,"StationName":"Test Port","StarSystem":"System A","Items":[]}
            """;
        using var session = new EddnSessionPublisher(
            sink,
            header("Commander A"),
            Path.GetTempPath(),
            location("System A", 123),
            initialHorizons: true,
            initialOdyssey: true,
            log: _ => { },
            companionReader: (_, _, _) => Task.FromResult(
                new EddnCompanionReadResult(JObject.Parse(marketJson), null)));

        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:00Z","event":"Market","MarketID":3228342528}
            """));
        await session.waitForCompanionReadsAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.Single(sink.messages);

        // Simulate async background persistence rejecting the first snapshot.
        sink.lastOnRejected!.Invoke();

        session.onJournalEntry(JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:05Z","event":"Market","MarketID":3228342528}
            """));
        await session.waitForCompanionReadsAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);

        Assert.Equal(2, sink.messages.Count);
    }

    [Theory]
    [InlineData("4.5.0.0 Beta", "r340000/r0 ")]
    [InlineData("4.5.0.0 Alpha", "r340000/r0 ")]
    [InlineData("4.4.1.0", "r332668/r0 ")]
    public void BetaAndAlphaClientsAreSuppressedAtSessionStart(string gameVersion, string gameBuild)
    {
        var sink = new RecordingSink();
        var logs = new List<string>();
        using var session = new EddnSessionPublisher(
            sink,
            new UploadPayloadHeader("Commander A", gameVersion, gameBuild, "2.0.95.0"),
            Path.GetTempPath(),
            location("System A", 123),
            initialHorizons: true,
            initialOdyssey: true,
            log: logs.Add);

        session.onJournalEntry(jump("System A", 123));

        Assert.Empty(sink.messages);
        Assert.Contains(logs, line => line.Contains("beta/alpha", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ReusedLiveBuildAndLegacySessionPublishAccordingToValidatorRules()
    {
        var liveSink = new RecordingSink();
        using (var live = new EddnSessionPublisher(
            liveSink,
            new UploadPayloadHeader("Commander A", "4.4.0.0", "r330116/r0 ", "2.0.95.0"),
            Path.GetTempPath(),
            location("System A", 123),
            initialHorizons: true,
            initialOdyssey: true,
            log: _ => { }))
        {
            live.onJournalEntry(jump("System A", 123));
        }

        Assert.Single(liveSink.messages);

        var legacySink = new RecordingSink();
        using (var legacy = new EddnSessionPublisher(
            legacySink,
            new UploadPayloadHeader("Commander A", "3.8.0.2100", "r280105/r0 ", "2.0.95.0"),
            Path.GetTempPath(),
            location("System A", 123),
            initialHorizons: true,
            initialOdyssey: false,
            log: _ => { }))
        {
            legacy.onJournalEntry(jump("System A", 123));
        }

        var legacyJump = Assert.Single(legacySink.messages).prepared.message;
        Assert.True(legacyJump.Value<bool>("horizons"));
        Assert.Null(legacyJump["odyssey"]);
    }

    [Fact]
    public async Task DuplicateNavRouteReadsAreDeduplicated()
    {
        var sink = new RecordingSink();
        var routeJson =
            """
            {"timestamp":"2026-11-10T12:00:00Z","event":"NavRoute","Route":[{"StarSystem":"System A","SystemAddress":123,"StarPos":[1,2,3],"StarClass":"K"}]}
            """;
        using var session = new EddnSessionPublisher(
            sink,
            header("Commander A"),
            Path.GetTempPath(),
            location("System A", 123),
            initialHorizons: true,
            initialOdyssey: true,
            log: _ => { },
            companionReader: (_, _, _) => Task.FromResult(
                new EddnCompanionReadResult(JObject.Parse(routeJson), null)));

        session.onJournalEntry(JObject.Parse("""{"timestamp":"2026-11-10T12:00:00Z","event":"NavRoute"}"""));
        await session.waitForCompanionReadsAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);

        session.onJournalEntry(JObject.Parse("""{"timestamp":"2026-11-10T12:00:05Z","event":"NavRoute"}"""));
        await session.waitForCompanionReadsAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);

        Assert.Single(sink.messages);
    }

    [Fact]
    public async Task TimelyStationSnapshotCanBeRepublishedAfterExpiryWindowWhileNavRouteStaysDeduplicated()
    {
        var sink = new RecordingSink();
        var readIndex = 0;
        var timestamps = new[]
        {
            "2026-11-10T12:00:00Z",
            "2026-11-10T12:30:00Z",
            "2026-11-10T12:55:00Z",
        };
        using var session = new EddnSessionPublisher(
            sink,
            header("Commander A"),
            Path.GetTempPath(),
            location("System A", 123),
            initialHorizons: true,
            initialOdyssey: true,
            log: _ => { },
            companionReader: (_, journalEvent, _) =>
            {
                var eventName = journalEvent.Value<string>("event");
                var ts = eventName == "Market"
                    ? timestamps[readIndex++]
                    : journalEvent.Value<string>("timestamp")!;
                var content = eventName == "Market"
                    ? JObject.Parse(
                        $$"""
                        {"timestamp":"{{ts}}","event":"Market","MarketID":3228342528,"StationName":"Test Port","StarSystem":"System A","Items":[]}
                        """)
                    : JObject.Parse(
                        $$"""
                        {"timestamp":"{{ts}}","event":"NavRoute","Route":[{"StarSystem":"System A","SystemAddress":123,"StarPos":[1,2,3],"StarClass":"G"}]}
                        """);
                return Task.FromResult(new EddnCompanionReadResult(content, null));
            });

        foreach (var ts in timestamps)
        {
            session.onJournalEntry(JObject.Parse(
                $$"""{"timestamp":"{{ts}}","event":"Market","MarketID":3228342528}"""));
            await session.waitForCompanionReadsAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);
        }

        Assert.Equal(2, sink.messages.Count(m => m.prepared.eventName == "Market"));

        session.onJournalEntry(JObject.Parse("""{"timestamp":"2026-11-10T12:00:00Z","event":"NavRoute"}"""));
        await session.waitForCompanionReadsAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);
        session.onJournalEntry(JObject.Parse("""{"timestamp":"2026-11-10T14:00:00Z","event":"NavRoute"}"""));
        await session.waitForCompanionReadsAsync().WaitAsync(TimeSpan.FromSeconds(2), ct);

        Assert.Single(sink.messages, m => m.prepared.eventName == "NavRoute");
    }

    [Fact]
    public void CodexEntryAndScanOrganicWithStatusAreBlockedWhenRuntimeAttributionFails()
    {
        var sink = new RecordingSink { attributionSafe = false };
        using var session = createSession(sink, "Commander A", location("System A", 123));
        var timestamp = DateTimeOffset.Parse("2026-11-10T12:00:05Z");
        var status = new EddnStatusSnapshot(timestamp, "System A 1", true, 12.5, -45.25);

        session.onJournalEntry(
            JObject.Parse(
                """
                {"timestamp":"2026-11-10T12:00:05Z","event":"CodexEntry","System":"System A","SystemAddress":123,"EntryID":1001,"Name":"$Codex_Ent_Stratum_Name;","Region":"$Codex_RegionName_18;","Category":"$Codex_Category_Biology;"}
                """),
            status);
        session.onJournalEntry(
            JObject.Parse(
                """
                {"timestamp":"2026-11-10T12:00:05Z","event":"ScanOrganic","ScanType":"Log","Genus":"$Codex_Ent_Stratum_Genus_Name;","Species":"$Codex_Ent_Stratum_01_Name;","SystemAddress":123,"Body":1}
                """),
            status);

        Assert.Empty(sink.messages);

        // Events that do not consume shared Status.json still proceed if attribution isn't paused yet.
        session.onJournalEntry(
            JObject.Parse(
                """
                {"timestamp":"2026-11-10T12:00:06Z","event":"CodexEntry","System":"System A","SystemAddress":123,"EntryID":1002,"Name":"$Codex_Ent_Stratum_Name;","Region":"$Codex_RegionName_18;","Category":"$Codex_Category_Biology;"}
                """),
            status: null);
        Assert.Single(sink.messages);
    }

    [Fact]
    public async Task JournalCallbackFinishingAfterDisposeDoesNotTouchDisposedState()
    {
        var sink = new BlockingBeginSink();
        var session = createSession(sink, "Commander A", location("System A", 123));
        var publishing = Task.Run(() =>
            session.onJournalEntry(jump("System A", 123)), ct);
        await sink.entered.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        session.Dispose();
        sink.release.TrySetResult();

        await publishing.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.Equal(0, sink.enqueueAttempts);
    }

    private static EddnSessionPublisher createSession(
        IEddnSessionSink sink,
        string commander,
        EddnLocationContext initialLocation,
        Action<string>? log = null)
    {
        return new EddnSessionPublisher(
            sink,
            header(commander),
            Path.GetTempPath(),
            initialLocation,
            initialHorizons: true,
            initialOdyssey: true,
            log: log ?? (_ => { }));
    }

    private static UploadPayloadHeader header(string commander)
    {
        return new UploadPayloadHeader(
            commander,
            "4.1.2.3",
            "r123/r0",
            "2.0.95.0");
    }

    private static EddnLocationContext location(string name, long address)
    {
        return new EddnLocationContext(name, address, [1, 2, 3]);
    }

    private static JObject jump(string system, long address)
    {
        return new JObject
        {
            ["timestamp"] = "2026-08-22T12:00:00Z",
            ["event"] = "FSDJump",
            ["StarSystem"] = system,
            ["SystemAddress"] = address,
            ["StarPos"] = new JArray(1, 2, 3),
        };
    }

    private sealed class RecordingSink : IEddnSessionSink
    {
        internal readonly List<(EddnPreparedMessage prepared, UploadPayloadHeader header)> messages = [];
        internal Action? lastOnRejected;
        internal bool attributionSafe = true;
        private long generation = 1;
        private bool enabled = true;

        public bool tryBeginIngestion(out long generation)
        {
            generation = this.generation;
            return enabled;
        }

        public bool isGenerationCurrent(long generation)
        {
            return enabled && this.generation == generation;
        }

        public bool verifyRuntimeAttribution(long expectedGeneration)
        {
            return attributionSafe && enabled && generation == expectedGeneration;
        }

        public bool tryEnqueue(
            EddnPreparedMessage prepared,
            UploadPayloadHeader header,
            long expectedGeneration,
            Action? onRejected = null)
        {
            if (!enabled || expectedGeneration != generation) return false;
            lastOnRejected = onRejected;
            messages.Add((
                prepared with { message = new JObject(prepared.message) },
                header.clone()));
            return true;
        }

        internal void invalidate()
        {
            generation++;
            enabled = false;
        }
    }

    private sealed class BlockingBeginSink : IEddnSessionSink
    {
        internal readonly TaskCompletionSource entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource release = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        internal int enqueueAttempts;

        public bool tryBeginIngestion(out long generation)
        {
            generation = 1;
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return true;
        }

        public bool isGenerationCurrent(long generation) => true;

        public bool verifyRuntimeAttribution(long expectedGeneration) => true;

        public bool tryEnqueue(
            EddnPreparedMessage prepared,
            UploadPayloadHeader header,
            long expectedGeneration,
            Action? onRejected = null)
        {
            enqueueAttempts++;
            return true;
        }
    }
}
