using Newtonsoft.Json.Linq;
using SrvSurvey.net;
using Xunit;

namespace SrvSurvey.Tests.Eddn;

public sealed class EddnMessageBuilderTests
{
    [Fact]
    public void CodexMessageUsesItsDedicatedSchemaAndElidesPersonalData()
    {
        var raw = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"CodexEntry","System":"Test A","SystemAddress":123,"EntryID":10,"Name":"$Codex_Ent_Bacterial_01_Name;","Name_Localised":"Bacterium","Region":"$Codex_RegionName_18;","Category":"$Codex_Category_Biology;","SubCategory":"$Codex_SubCategory_Organic_Structures;","IsNewEntry":true,"NewTraitsDiscovered":true,"Traits":["$Codex_Ent_Trait_Name;"]}
            """);

        var built = EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(statusBody: "Test A 1", trackedBody: "Test A 1", trackedBodyId: 4),
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.NotNull(prepared);
        Assert.Equal("https://eddn.edcd.io/schemas/codexentry/1", prepared.schemaRef);
        Assert.Equal("Test A", prepared.message.Value<string>("System"));
        Assert.Null(prepared.message["StarSystem"]);
        Assert.Null(prepared.message["Name_Localised"]);
        Assert.Null(prepared.message["IsNewEntry"]);
        Assert.Null(prepared.message["NewTraitsDiscovered"]);
        Assert.Equal("Test A 1", prepared.message.Value<string>("BodyName"));
        Assert.Equal(4, prepared.message.Value<int>("BodyID"));
        Assert.Equal([1.5, -2, 3], prepared.message["StarPos"]!.Values<double>());
        Assert.True(prepared.message.Value<bool>("odyssey"));
        Assert.True(prepared.message.Value<bool>("horizons"));
    }

    [Fact]
    public void CodexBodyIdRequiresStatusAndTrackedBodyAgreementWhileKeepingKnownStatusName()
    {
        var raw = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"CodexEntry","System":"Test A","SystemAddress":123,"EntryID":10}
            """);

        var built = EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(statusBody: "Test A 2", trackedBody: "Test A 1", trackedBodyId: 4),
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.Equal("Test A 2", prepared!.message.Value<string>("BodyName"));
        Assert.Null(prepared.message["BodyID"]);
    }

    [Fact]
    public void CodexWithExplicitConflictingBodyIdDoesNotAdoptStatusBodyName()
    {
        var raw = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"CodexEntry","System":"Test A","SystemAddress":123,"EntryID":10,"BodyID":9}
            """);

        var built = EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(statusBody: "Test A 1", trackedBody: "Test A 1", trackedBodyId: 4),
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.Equal(9, prepared!.message.Value<int>("BodyID"));
        Assert.Null(prepared.message["BodyName"]);
    }

    [Fact]
    public void CodexMessagePreservesJournalBodyIdentityOverCurrentContext()
    {
        var raw = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"CodexEntry","System":"Test A","SystemAddress":123,"EntryID":10,"BodyName":"Test A 9","BodyID":9}
            """);

        var built = EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(statusBody: "Test A 1", trackedBody: "Test A 1", trackedBodyId: 4),
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.Equal("Test A 9", prepared!.message.Value<string>("BodyName"));
        Assert.Equal(9, prepared.message.Value<int>("BodyID"));
    }

    [Fact]
    public void CodexMessageDoesNotCombineConflictingJournalAndContextBodyIdentity()
    {
        var raw = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"CodexEntry","System":"Test A","SystemAddress":123,"EntryID":10,"BodyName":"Test A 9"}
            """);

        var built = EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(statusBody: "Test A 1", trackedBody: "Test A 1", trackedBodyId: 4),
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.Equal("Test A 9", prepared!.message.Value<string>("BodyName"));
        Assert.Null(prepared.message["BodyID"]);
    }

    [Fact]
    public void CodexRejectsInvalidTraitsAndStaleLocation()
    {
        var invalidTrait = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"CodexEntry","System":"Test A","SystemAddress":123,"EntryID":10,"Traits":[""]}
            """);
        Assert.False(EddnMessageSanitizer.tryBuildJournal(
            invalidTrait,
            context(),
            out _,
            out var traitReason));
        Assert.Contains("Traits", traitReason);

        var stale = new JObject(invalidTrait)
        {
            ["Traits"] = new JArray("$Codex_Ent_Trait_Name;"),
            ["SystemAddress"] = 999,
        };
        Assert.False(EddnMessageSanitizer.tryBuildJournal(
            stale,
            context(),
            out _,
            out var locationReason));
        Assert.Contains("tracked system", locationReason);
    }

    [Theory]
    [InlineData("Log", true, true)]
    [InlineData("Sample", true, false)]
    [InlineData("Analyse", false, false)]
    public void ScanOrganicPublishesLogAndSampleWithExactEventTimeCoordinatesOnly(
        string scanType,
        bool expectedBuilt,
        bool matchingStatusTimestamp)
    {
        var raw = JObject.Parse(
            $$"""
            {"timestamp":"2026-11-10T12:00:02Z","event":"ScanOrganic","ScanType":"{{scanType}}","Genus":"$Genus_Name;","Genus_Localised":"Genus","Species":"$Species_Name;","Variant":"$Variant_Name;","SystemAddress":123,"Body":4}
            """);
        var status = new EddnStatusSnapshot(
            DateTimeOffset.Parse(matchingStatusTimestamp ? "2026-11-10T12:00:02Z" : "2026-11-10T12:00:03Z"),
            "Test A 1",
            hasLatLong: true,
            latitude: 12.5,
            longitude: -43.25);

        var built = EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(statusBody: "Test A 1", trackedBody: "Test A 1", trackedBodyId: 4, status: status),
            out var prepared,
            out var reason);

        Assert.Equal(expectedBuilt, built);
        if (!expectedBuilt) return;

        Assert.Equal("https://eddn.edcd.io/schemas/scanorganic/1", prepared!.schemaRef);
        Assert.Equal(4, prepared.message.Value<int>("BodyID"));
        Assert.Null(prepared.message["Body"]);
        Assert.Null(prepared.message["Genus_Localised"]);
        Assert.Equal("Test A", prepared.message.Value<string>("StarSystem"));
        Assert.Equal("Test A 1", prepared.message.Value<string>("BodyName"));
        if (matchingStatusTimestamp)
        {
            Assert.Equal(12.5, prepared.message.Value<double>("Latitude"));
            Assert.Equal(-43.25, prepared.message.Value<double>("Longitude"));
        }
        else
        {
            Assert.Null(prepared.message["Latitude"]);
            Assert.Null(prepared.message["Longitude"]);
        }
    }

    [Fact]
    public void ScanOrganicOmitsOutOfRangeOrNonFiniteSurfaceCoordinates()
    {
        var raw = JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:02Z","event":"ScanOrganic","ScanType":"Log","Genus":"$Genus_Name;","Species":"$Species_Name;","SystemAddress":123,"Body":4}
            """);
        var badStatus = new EddnStatusSnapshot(
            DateTimeOffset.Parse("2026-11-10T12:00:02Z"),
            "Test A 1",
            hasLatLong: true,
            latitude: 95.0,
            longitude: double.NaN);

        var built = EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(statusBody: "Test A 1", trackedBody: "Test A 1", trackedBodyId: 4, status: badStatus),
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.Null(prepared!.message["Latitude"]);
        Assert.Null(prepared.message["Longitude"]);
    }

    [Theory]
    [InlineData(127000000L)]
    [InlineData(127500123L)]
    [InlineData(127999999L)]
    public void TemporaryOperationsStationsAreExcludedFromJournalAndCompanionUploads(long marketId)
    {
        var docked = JObject.Parse(
            $$"""
            {"timestamp":"2026-11-10T12:00:00Z","event":"Docked","StarSystem":"Test A","SystemAddress":123,"MarketID":{{marketId}},"StationName":"$Operations_Runner_Name;"}
            """);
        Assert.False(EddnMessageSanitizer.tryBuildJournal(docked, context(), out _, out var journalReason));
        Assert.Contains("temporary Operations", journalReason);

        var market = JObject.Parse(
            $$"""
            {"timestamp":"2026-11-10T12:00:00Z","event":"Market","MarketID":{{marketId}},"StationName":"$Operations_Runner_Name;","StarSystem":"Test A","Items":[]}
            """);
        Assert.False(EddnMessageSanitizer.tryBuildCompanion(market, context(), out _, out var companionReason));
        Assert.Contains("temporary Operations", companionReason);
    }

    public static TheoryData<string> GenericEvents => new()
    {
        "Docked",
        "FSDJump",
        "CarrierJump",
        "Scan",
        "Location",
        "SAASignalsFound",
    };

    [Theory]
    [MemberData(nameof(GenericEvents))]
    public void GenericJournalEventsUseTheJournalSchema(string eventName)
    {
        var raw = new JObject
        {
            ["timestamp"] = "2026-07-28T12:00:00Z",
            ["event"] = eventName,
            ["SystemAddress"] = 123,
        };
        if (eventName != "SAASignalsFound") raw["StarSystem"] = "Test A";
        if (eventName is "FSDJump" or "CarrierJump" or "Location")
            raw["StarPos"] = new JArray(1.5, -2, 3);

        var built = EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(),
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.Equal("https://eddn.edcd.io/schemas/journal/1", prepared!.schemaRef);
        Assert.Equal("Test A", prepared.message.Value<string>("StarSystem"));
        Assert.Equal([1.5, -2, 3], prepared.message["StarPos"]!.Values<double>());
    }

    [Fact]
    public void GenericJournalMessageRemovesSchemaAndPrivacyFieldsRecursively()
    {
        var raw = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"FSDJump","StarSystem":"Test A","StarPos":[1.5,-2,3],"SystemAddress":123,"FuelLevel":20,"Wanted":false,"Factions":[{"Name":"Test Faction","Name_Localised":"Localized","MyReputation":75,"HomeSystem":"Sol"}]}
            """);

        var built = EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(),
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.Null(prepared!.message["FuelLevel"]);
        Assert.Null(prepared.message["Wanted"]);
        var faction = Assert.IsType<JObject>(prepared.message["Factions"]![0]);
        Assert.Equal("Test Faction", faction.Value<string>("Name"));
        Assert.Null(faction["Name_Localised"]);
        Assert.Null(faction["MyReputation"]);
        Assert.Null(faction["HomeSystem"]);
    }

    [Fact]
    public void DockedDoesNotInjectBodyOrBodyTypeFromTrackedPlanet()
    {
        var raw = JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:00Z","event":"Docked","StarSystem":"Test A","SystemAddress":123,"MarketID":3228342528,"StationName":"Test Port","StationType":"Orbis"}
            """);

        Assert.True(EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(statusBody: "Test A 1", trackedBody: "Test A 1", trackedBodyId: 4),
            out var prepared,
            out var reason), reason);
        Assert.Null(prepared!.message["Body"]);
        Assert.Null(prepared.message["BodyType"]);

        raw["Body"] = "Test A 1";
        raw["BodyType"] = "Planet";
        Assert.True(EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(statusBody: "Test A 1", trackedBody: "Test A 1", trackedBodyId: 4),
            out var withJournalBody,
            out reason), reason);
        Assert.Equal("Test A 1", withJournalBody!.message.Value<string>("Body"));
        Assert.Equal("Planet", withJournalBody.message.Value<string>("BodyType"));
    }

    [Fact]
    public void UnknownExpansionFlagsAreOmittedFromTheMessage()
    {
        var raw = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"Location","StarSystem":"Test A","StarPos":[1.5,-2,3],"SystemAddress":123}
            """);

        var built = EddnMessageSanitizer.tryBuildJournal(
            raw,
            new EddnMessageContext(location(), horizons: true, odyssey: null),
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.True(prepared!.message.Value<bool>("horizons"));
        Assert.Null(prepared.message["odyssey"]);
    }

    public static TheoryData<string, string, string> DedicatedJournalEvents => new()
    {
        {
            "FSSDiscoveryScan",
            "fssdiscoveryscan/1",
            "{\"SystemName\":\"Test A\",\"SystemAddress\":123,\"BodyCount\":4,\"NonBodyCount\":2,\"Progress\":0.5}"
        },
        {
            "NavBeaconScan",
            "navbeaconscan/1",
            "{\"SystemAddress\":123,\"NumBodies\":4}"
        },
        {
            "ScanBaryCentre",
            "scanbarycentre/1",
            "{\"StarSystem\":\"Test A\",\"SystemAddress\":123,\"BodyID\":4}"
        },
        {
            "FSSAllBodiesFound",
            "fssallbodiesfound/1",
            "{\"SystemName\":\"Test A\",\"SystemAddress\":123,\"Count\":4}"
        },
        {
            "FSSBodySignals",
            "fssbodysignals/1",
            "{\"SystemAddress\":123,\"BodyID\":4,\"BodyName\":\"Test A 1\",\"Signals\":[{\"Type\":\"$SAA_SignalType_Biological;\",\"Type_Localised\":\"Biological\",\"Count\":2}]}"
        },
        {
            "ApproachSettlement",
            "approachsettlement/1",
            "{\"SystemAddress\":123,\"Name\":\"Test Base\",\"BodyID\":4,\"BodyName\":\"Test A 1\",\"Latitude\":1.25,\"Longitude\":-2.5}"
        },
        {
            "DockingDenied",
            "dockingdenied/1",
            "{\"MarketID\":3228342528,\"StationName\":\"Test Port\",\"Reason\":\"NoSpace\"}"
        },
        {
            "DockingGranted",
            "dockinggranted/1",
            "{\"MarketID\":3228342528,\"StationName\":\"Test Port\",\"LandingPad\":3}"
        },
    };

    [Theory]
    [MemberData(nameof(DedicatedJournalEvents))]
    public void DedicatedJournalEventsUseTheirCurrentSchemas(
        string eventName,
        string schema,
        string fields)
    {
        var raw = JObject.Parse(fields);
        raw["timestamp"] = "2026-07-28T12:00:00Z";
        raw["event"] = eventName;

        var built = EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(),
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.Equal("https://eddn.edcd.io/schemas/" + schema, prepared!.schemaRef);
        Assert.DoesNotContain(
            prepared.message.DescendantsAndSelf().OfType<JProperty>(),
            property => property.Name.EndsWith("_Localised", StringComparison.Ordinal));
        if (eventName == "FSSDiscoveryScan") Assert.Null(prepared.message["Progress"]);
    }

    [Fact]
    public void MarketFileMapsCanonicalPublicCommodityDataIncludingAnEmptyMarket()
    {
        var market = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"Market","MarketID":3228342528,"StationName":"Test Port","StationType":"FleetCarrier","StarSystem":"Test A","CarrierDockingAccess":"all","Items":[{"id":1,"Name":"$gold_name;","Name_Localised":"Gold","Category":"$MARKET_category_metals;","MeanPrice":100,"BuyPrice":90,"Stock":10,"StockBracket":2,"SellPrice":80,"Demand":0,"DemandBracket":0,"Producer":true},{"Name":"$Gold_name;","Category":"$MARKET_category_metals;","MeanPrice":100,"BuyPrice":90,"Stock":10,"StockBracket":2,"SellPrice":80,"Demand":0,"DemandBracket":0},{"Name":"$drones_name;","MeanPrice":101,"BuyPrice":101,"Stock":10,"StockBracket":2,"SellPrice":0,"Demand":0,"DemandBracket":0},{"Name":"illegal","Legality":"Illegal","MeanPrice":1,"BuyPrice":1,"Stock":1,"StockBracket":1,"SellPrice":1,"Demand":1,"DemandBracket":1},{"Name":"hidden","Category":"NonMarketable","MeanPrice":1,"BuyPrice":1,"Stock":1,"StockBracket":1,"SellPrice":1,"Demand":1,"DemandBracket":1}]}
            """);

        var built = EddnMessageSanitizer.tryBuildCompanion(
            market,
            context(),
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.Equal("https://eddn.edcd.io/schemas/commodity/3", prepared!.schemaRef);
        var commodity = Assert.IsType<JObject>(Assert.Single((JArray)prepared.message["commodities"]!));
        Assert.Equal("gold", commodity.Value<string>("name"));
        Assert.Null(commodity["id"]);
        Assert.Equal(["Producer"], commodity["statusFlags"]!.Values<string>());
        Assert.Contains(
            "\"timestamp\":\"2026-07-28T12:00:00Z\"",
            prepared.message.ToString(Newtonsoft.Json.Formatting.None));

        market["Items"] = JArray.Parse(
            """
            [{"Name":"$silver_name;","MeanPrice":5000,"BuyPrice":0,"Stock":0,"StockBracket":"","SellPrice":4800,"Demand":10,"DemandBracket":""},{"Name":"$badbracket_name;","MeanPrice":100,"BuyPrice":90,"Stock":10,"StockBracket":4,"SellPrice":80,"Demand":0,"DemandBracket":0},{"Name":"$badstring_name;","MeanPrice":100,"BuyPrice":90,"Stock":10,"StockBracket":"high","SellPrice":80,"Demand":0,"DemandBracket":0}]
            """);
        Assert.True(EddnMessageSanitizer.tryBuildCompanion(
            market,
            context(),
            out var blankBracket,
            out reason), reason);
        var silver = Assert.IsType<JObject>(Assert.Single((JArray)blankBracket!.message["commodities"]!));
        Assert.Equal("silver", silver.Value<string>("name"));
        Assert.Equal(string.Empty, silver.Value<string>("stockBracket"));
        Assert.Equal(string.Empty, silver.Value<string>("demandBracket"));

        market["Items"] = new JArray();
        Assert.True(EddnMessageSanitizer.tryBuildCompanion(
            market,
            context(),
            out var empty,
            out reason), reason);
        Assert.Empty((JArray)empty!.message["commodities"]!);
    }

    [Fact]
    public void OutfittingUsesV3WhenCompleteDetailsExistAndFallsBackToV2Otherwise()
    {
        var detailed = JObject.Parse(
            """
            {"timestamp":"2026-11-10T12:00:00Z","event":"Outfitting","MarketID":3228342528,"StationName":"Test Port","StarSystem":"Test A","Horizons":true,"Items":[{"id":128049382,"Name":"int_fighterbay_size5_class1","BuyPrice":12345},{"id":128049382,"Name":"INT_FIGHTERBAY_SIZE5_CLASS1","BuyPrice":12345},{"id":128049400,"Name":"hpt_beamlaser_fixed_small","BuyPrice":5000,"BuyMercCoinsPrice":10},{"id":128049401,"Name":"sidewinder_armour_grade1","BuyPrice":5000},{"id":128049402,"Name":"armour_invalid_prefix","BuyPrice":5000},{"id":999,"Name":"int_planetapproachsuite","BuyPrice":500}]}
            """);
        Assert.True(EddnMessageSanitizer.tryBuildCompanion(
            detailed,
            context(),
            out var v3,
            out var reason), reason);
        Assert.Equal("https://eddn.edcd.io/schemas/outfitting/3", v3!.schemaRef);
        var v3Modules = Assert.IsType<JArray>(v3.message["modules"]);
        Assert.Equal(3, v3Modules.Count);
        Assert.Equal("Hpt_beamlaser_fixed_small", v3Modules[0]!["Name"]!.Value<string>());
        Assert.Equal(10L, v3Modules[0]!["BuyMercCoinsPrice"]!.Value<long>());
        Assert.Equal("Int_fighterbay_size5_class1", v3Modules[1]!["Name"]!.Value<string>());
        Assert.Equal(0L, v3Modules[1]!["BuyMercCoinsPrice"]!.Value<long>());
        Assert.Equal("sidewinder_Armour_grade1", v3Modules[2]!["Name"]!.Value<string>());

        var legacy = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"Outfitting","MarketID":3228342528,"StationName":"Test Port","StarSystem":"Test A","Horizons":true,"Items":[{"Name":"int_fighterbay_size5_class1"},{"Name":"INT_FIGHTERBAY_SIZE5_CLASS1"},{"Name":"hpt_beamlaser_fixed_small"},{"Name":"int_planetapproachsuite"},{"Name":"cockpit_livery"},{"Name":"Int_DroneControl_Collection_Size1_Class1","SKU":"ODYSSEY"}]}
            """);
        Assert.True(EddnMessageSanitizer.tryBuildCompanion(
            legacy,
            context(),
            out var v2,
            out reason), reason);
        Assert.Equal("https://eddn.edcd.io/schemas/outfitting/2", v2!.schemaRef);
        Assert.Equal(
            ["Hpt_beamlaser_fixed_small", "Int_fighterbay_size5_class1"],
            v2.message["modules"]!.Values<string>());
        Assert.True(v2.message.Value<bool>("horizons"));
    }

    [Fact]
    public void ShipyardFiltersAndDeduplicatesPublicShipTypes()
    {
        var shipyard = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"Shipyard","MarketID":3228342528,"StationName":"Test Port","StarSystem":"Test A","Horizons":true,"AllowCobraMkIV":false,"PriceList":[{"ShipType":"Krait_MkII"},{"ShipType":"krait_mkii"},{"ShipType":"adder"}]}
            """);
        Assert.True(EddnMessageSanitizer.tryBuildCompanion(
            shipyard,
            context(),
            out var ships,
            out var reason), reason);
        Assert.Equal("https://eddn.edcd.io/schemas/shipyard/2", ships!.schemaRef);
        Assert.Equal(["Krait_MkII", "adder"], ships.message["ships"]!.Values<string>());
        Assert.False(ships.message.Value<bool>("allowCobraMkIV"));

        // Also accept lowercase Pricelist casing.
        var lowercase = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"Shipyard","MarketID":3228342528,"StationName":"Test Port","StarSystem":"Test A","Horizons":false,"Pricelist":[{"ShipType":"sidewinder"}]}
            """);
        Assert.True(EddnMessageSanitizer.tryBuildCompanion(
            lowercase,
            context(),
            out var lowerShips,
            out reason), reason);
        Assert.Equal(["sidewinder"], lowerShips!.message["ships"]!.Values<string>());
        Assert.False(lowerShips.message.Value<bool>("horizons"));
        Assert.True(lowerShips.message.Value<bool>("odyssey"));
    }

    [Fact]
    public void FleetCarrierMaterialsAndNavRouteUseCompanionFileContents()
    {
        var materials = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"FCMaterials","MarketID":3700710912,"CarrierName":"TEST CARRIER","CarrierID":"ABC-123","Items":[{"id":1,"Name":"$memorychip_name;","Name_Localised":"Memory Chip","Price":600,"Stock":5,"Demand":0}]}
            """);
        Assert.True(EddnMessageSanitizer.tryBuildCompanion(
            materials,
            context(),
            out var fc,
            out var reason), reason);
        Assert.Equal("https://eddn.edcd.io/schemas/fcmaterials_journal/1", fc!.schemaRef);
        Assert.Null(fc.message["Items"]![0]!["Name_Localised"]);

        var route = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"NavRoute","Route":[{"StarSystem":"Sol","SystemAddress":10477373803,"StarPos":[0,0,0],"StarClass":"G"},{"StarSystem":"Sol","SystemAddress":10477373803,"StarPos":[0,0,0],"StarClass":"G"},{"StarSystem":"Bad","SystemAddress":-42,"StarPos":[1,2,3],"StarClass":"M"},{"StarSystem":"Placeholder","SystemAddress":999,"StarPos":[0,0,0],"StarClass":"M"},{"StarSystem":"Test A","SystemAddress":123,"StarPos":[1.5,-2,3],"StarClass":"K","Unexpected":"removed"}]}
            """);
        Assert.True(EddnMessageSanitizer.tryBuildCompanion(
            route,
            context(),
            out var nav,
            out reason), reason);
        Assert.Equal("https://eddn.edcd.io/schemas/navroute/1", nav!.schemaRef);
        var hops = Assert.IsType<JArray>(nav.message["Route"]);
        Assert.Equal(2, hops.Count);
        Assert.Equal("Sol", hops[0]!["StarSystem"]!.Value<string>());
        Assert.Equal("Test A", hops[1]!["StarSystem"]!.Value<string>());
        Assert.Null(hops[1]!["Unexpected"]);

        // Empty NavRoute carries no route data and is skipped (NAV-001 / structure).
        route["Route"] = new JArray();
        Assert.False(EddnMessageSanitizer.tryBuildCompanion(
            route,
            context(),
            out var cleared,
            out reason));
        Assert.Null(cleared);
    }

    [Fact]
    public void JournalEventsStripDisallowedAndNestedPersonalKeysIncludingLocationActiveFine()
    {
        var raw = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"Location","Docked":true,"ActiveFine":true,"CockpitBreach":true,"Wanted":true,"Bounty":500,"Commander":"Secret","FID":"F123","Credits":999,"Loan":0,"ShipID":7,"ShipName":"My Ship","ShipIdent":"ABC","FuelCapacity":32,"Reputation":10.5,"StarSystem":"Test A","SystemAddress":123,"StarPos":[1.5,-2,3],"MarketID":3228342528,"StationName":"Test Port","Factions":[{"Name":"Public Faction","Influence":0.5,"MyReputation":12.3,"HomeSystem":"Test A","HappiestSystem":true,"SquadronFaction":true,"Extra":{"Bounty":100}}]}
            """);

        Assert.True(EddnMessageSanitizer.tryBuildJournal(
            raw,
            context(),
            out var prepared,
            out var reason), reason);

        foreach (var forbidden in new[]
        {
            "ActiveFine", "CockpitBreach", "Wanted", "Bounty", "Commander", "FID",
            "Credits", "Loan", "ShipID", "ShipName", "ShipIdent", "FuelCapacity", "Reputation",
        })
        {
            Assert.Null(prepared!.message[forbidden]);
        }

        var faction = Assert.IsType<JObject>(Assert.Single((JArray)prepared!.message["Factions"]!));
        Assert.Null(faction["MyReputation"]);
        Assert.Null(faction["HomeSystem"]);
        Assert.Null(faction["HappiestSystem"]);
        Assert.Null(faction["SquadronFaction"]);
        Assert.Null(faction["Extra"]!["Bounty"]);
    }

    [Fact]
    public void CodexAndScanOrganicOmitBlankBodyNameAndVariantAndValidateCoordinates()
    {
        var codex = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"CodexEntry","System":"Test A","SystemAddress":123,"EntryID":10,"Name":"$Codex_Entry_Name;","Region":"$Codex_RegionName_18;","Category":"$Codex_Category_Biology;","SubCategory":"$Codex_SubCategory_Organic_Structures;","BodyName":"   ","Latitude":95.0,"Longitude":12.0}
            """);
        Assert.True(EddnMessageSanitizer.tryBuildJournal(
            codex,
            context(statusBody: "Test A 2"),
            out var cdxPrepared,
            out var reason), reason);
        Assert.Equal("Test A 2", cdxPrepared!.message.Value<string>("BodyName"));
        Assert.Null(cdxPrepared.message["Latitude"]);
        Assert.Null(cdxPrepared.message["Longitude"]);

        // Without status fallback, blank BodyName must be omitted rather than sent empty (CDX-001).
        Assert.True(EddnMessageSanitizer.tryBuildJournal(
            codex,
            context(),
            out var cdxNoFallback,
            out reason), reason);
        Assert.False(cdxNoFallback!.message.ContainsKey("BodyName"));

        var organic = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"ScanOrganic","ScanType":"Sample","Genus":"$Genus_Name;","Species":"$Species_Name;","Variant":"","SystemAddress":123,"Body":4,"BodyName":""}
            """);
        Assert.True(EddnMessageSanitizer.tryBuildJournal(
            organic,
            context(),
            out var scoPrepared,
            out reason), reason);
        Assert.False(scoPrepared!.message.ContainsKey("BodyName"));
        Assert.False(scoPrepared.message.ContainsKey("Variant"));

        var badSettlement = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"ApproachSettlement","SystemAddress":123,"Name":"Test Base","BodyID":4,"BodyName":"Test A 1","Latitude":95.0,"Longitude":-2.5}
            """);
        Assert.False(EddnMessageSanitizer.tryBuildJournal(
            badSettlement,
            context(),
            out _,
            out reason));
    }

    [Fact]
    public void MarketIdBoundsAndNoMarketSentinelAreHandledWithoutThrowing()
    {
        var noMarketDocked = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"Docked","StarSystem":"Test A","SystemAddress":123,"StationName":"No Market Port","MarketID":18446744073709551615}
            """);
        Assert.True(EddnMessageSanitizer.tryBuildJournal(
            noMarketDocked,
            context(),
            out var docked,
            out var reason), reason);
        Assert.Contains("18446744073709551615", docked!.message.ToString(Newtonsoft.Json.Formatting.None));

        var noMarketCompanion = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"Market","StarSystem":"Test A","StationName":"No Market Port","MarketID":18446744073709551615,"Items":[]}
            """);
        Assert.False(EddnMessageSanitizer.tryBuildCompanion(
            noMarketCompanion,
            context(),
            out _,
            out _));

        foreach (var badId in new long[] { -579228928, 0, 42, 126_999_999 })
        {
            var raw = JObject.Parse(
                $$"""
                {"timestamp":"2026-07-28T12:00:00Z","event":"DockingGranted","MarketID":{{badId}},"StationName":"Test Port","LandingPad":1}
                """);
            Assert.False(EddnMessageSanitizer.tryBuildJournal(raw, context(), out _, out _));
        }
    }

    [Fact]
    public void GetLocationAndExpansionFlagsEnforceValidatorRules()
    {
        var nonSolOrigin = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"FSDJump","StarSystem":"Not Sol","SystemAddress":123,"StarPos":[0,0,0]}
            """);
        Assert.Null(EddnMessageSanitizer.getLocation(nonSolOrigin));

        var solOrigin = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"FSDJump","StarSystem":"Sol","SystemAddress":10477373803,"StarPos":[0,0,0]}
            """);
        Assert.NotNull(EddnMessageSanitizer.getLocation(solOrigin));

        var emptyBodySignals = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"FSSBodySignals","SystemAddress":123,"BodyID":4,"BodyName":"Test A 1","Signals":[]}
            """);
        Assert.False(EddnMessageSanitizer.tryBuildJournal(emptyBodySignals, context(), out _, out _));

        var jump = JObject.Parse(
            """
            {"timestamp":"2026-07-28T08:00:00.500-04:00","event":"FSDJump","StarSystem":"Test A","SystemAddress":123,"StarPos":[1.5,-2,3]}
            """);
        // Missing horizons on journal/1 is rejected (GEN-027J).
        Assert.False(EddnMessageSanitizer.tryBuildJournal(
            jump,
            new EddnMessageContext(location(), horizons: null, odyssey: true),
            out _,
            out _));

        // Legacy 3.x omits odyssey even if set (GEN-025), and non-Z offset normalizes to UTC Z (GEN-021).
        Assert.True(EddnMessageSanitizer.tryBuildJournal(
            jump,
            new EddnMessageContext(location(), horizons: true, odyssey: false, isLegacy: true),
            out var legacyJump,
            out var reason), reason);
        Assert.True(legacyJump!.message.Value<bool>("horizons"));
        Assert.Null(legacyJump.message["odyssey"]);
        Assert.Equal("2026-07-28T12:00:00.5Z", legacyJump.message.Value<string>("timestamp"));

        // odyssey=true with horizons=false omits odyssey on journal/1 (GEN-026).
        Assert.True(EddnMessageSanitizer.tryBuildJournal(
            jump,
            new EddnMessageContext(location(), horizons: false, odyssey: true),
            out var inconsistentFlags,
            out reason), reason);
        Assert.False(inconsistentFlags!.message.Value<bool>("horizons"));
        Assert.Null(inconsistentFlags.message["odyssey"]);

        // Invalid raw StarPos on a journal/1 event is replaced with the validated location coordinates.
        var badRawStarPos = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"Location","StarSystem":"Test A","SystemAddress":123,"StarPos":[0,0,0]}
            """);
        Assert.True(EddnMessageSanitizer.tryBuildJournal(
            badRawStarPos,
            context(),
            out var repairedLocation,
            out reason), reason);
        Assert.Equal([1.5, -2.0, 3.0], repairedLocation!.message["StarPos"]!.Values<double>());
    }

    [Fact]
    public void SignalBatchDropsMissionSignalsAndPrivateOrUnsupportedFields()
    {
        var pending = new[]
        {
            JObject.Parse(
                """
                {"timestamp":"2026-07-28T12:00:00Z","event":"FSSSignalDiscovered","SystemAddress":123,"SignalName":"$MULTIPLAYER_SCENARIO42_TITLE;","SignalName_Localised":"Signal","SignalType":"FleetCarrier","TimeRemaining":900}
                """),
            JObject.Parse(
                """
                {"timestamp":"2026-07-28T12:00:01Z","event":"FSSSignalDiscovered","SystemAddress":123,"SignalName":"Mission","USSType":"$USS_Type_MissionTarget;"}
                """),
            JObject.Parse(
                """
                {"timestamp":"2026-07-28T12:00:02Z","event":"FSSSignalDiscovered","SystemAddress":999,"SignalName":"Wrong system"}
                """),
        };

        var built = EddnMessageSanitizer.tryBuildSignalBatch(
            pending,
            location(),
            horizons: true,
            odyssey: true,
            out var prepared,
            out var reason);

        Assert.True(built, reason);
        Assert.Equal("https://eddn.edcd.io/schemas/fsssignaldiscovered/1", prepared!.schemaRef);
        var signal = Assert.IsType<JObject>(Assert.Single((JArray)prepared.message["signals"]!));
        Assert.Equal("$MULTIPLAYER_SCENARIO42_TITLE;", signal.Value<string>("SignalName"));
        Assert.Null(signal["SignalName_Localised"]);
        Assert.Null(signal["TimeRemaining"]);
        Assert.Null(signal["SystemAddress"]);
        Assert.Null(signal["event"]);
        Assert.Contains(
            "\"timestamp\":\"2026-07-28T12:00:00Z\"",
            prepared.message.ToString(Newtonsoft.Json.Formatting.None));
    }

    private static EddnMessageContext context(
        string? statusBody = null,
        string? trackedBody = null,
        int? trackedBodyId = null,
        EddnStatusSnapshot? status = null)
    {
        return new EddnMessageContext(
            location(),
            horizons: true,
            odyssey: true,
            statusBody,
            trackedBody,
            trackedBodyId,
            status);
    }

    private static EddnLocationContext location()
    {
        return new EddnLocationContext("Test A", 123, [1.5, -2, 3]);
    }
}
