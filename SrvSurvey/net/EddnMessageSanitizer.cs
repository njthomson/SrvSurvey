using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace SrvSurvey.net
{
    internal sealed record EddnLocationContext(
        string systemName,
        long systemAddress,
        double[] starPosition);

    internal sealed record EddnStatusSnapshot(
        DateTimeOffset? timestamp,
        string? bodyName,
        bool hasLatLong,
        double latitude,
        double longitude);

    internal sealed record EddnMessageContext(
        EddnLocationContext? location,
        bool? horizons,
        bool? odyssey,
        string? statusBodyName = null,
        string? trackedBodyName = null,
        int? trackedBodyId = null,
        string? trackedBodyType = null,
        EddnStatusSnapshot? status = null,
        bool isLegacy = false);

    internal enum MarketIdStatus
    {
        Missing,
        Valid,
        NoMarketSentinel,
        Invalid,
    }

    internal readonly record struct MarketIdInfo(MarketIdStatus status, long value = 0);

    internal sealed record EddnPreparedMessage(
        string eventName,
        string schemaRef,
        JObject message);

    /// <summary>
    /// Builds schema-specific EDDN messages from journal events and the
    /// companion JSON files written by Elite Dangerous.
    /// </summary>
    internal static class EddnMessageSanitizer
    {
        private const string schemaRoot = "https://eddn.edcd.io/schemas/";
        private const string horizonsSku = "ELITE_HORIZONS_V_PLANETARY_LANDINGS";
        private const string temporaryStationReason = "the station is a temporary Operations instance";
        private const string invalidMarketIdReason = "the station MarketID was outside persistent galaxy bounds";
        private const long temporaryMarketIdMin = 127_000_000;
        private const long temporaryMarketIdMax = 127_999_999;
        private static readonly TimeSpan regexTimeout = TimeSpan.FromSeconds(1);

        private static readonly HashSet<string> genericEvents = new(StringComparer.Ordinal)
        {
            "Docked",
            "FSDJump",
            "CarrierJump",
            "Scan",
            "Location",
            "SAASignalsFound",
        };

        private static readonly HashSet<string> companionEvents = new(StringComparer.Ordinal)
        {
            "Market",
            "Outfitting",
            "Shipyard",
            "FCMaterials",
            "NavRoute",
        };

        // Top-level properties disallowed by EDDN journal-v1.0.json across all journal/1 events.
        private static readonly string[] journalDisallowedKeys =
        [
            "ActiveFine",
            "CockpitBreach",
            "BoostUsed",
            "FuelLevel",
            "FuelUsed",
            "JumpDist",
            "Latitude",
            "Longitude",
            "Wanted",
            "IsNewEntry",
            "NewTraitsDiscovered",
            "Traits",
            "VoucherAmount",
        ];

        // Commander-specific keys forbidden at any depth by EDDN Developers.md (GEN-034).
        private static readonly HashSet<string> personalDataKeys = new(StringComparer.Ordinal)
        {
            "FID",
            "Commander",
            "Credits",
            "Loan",
            "ShipID",
            "ShipName",
            "ShipIdent",
            "FuelCapacity",
            "Reputation",
            "MyReputation",
            "Wanted",
            "ActiveFine",
            "Bounty",
        };

        private static readonly Regex canonicalCommodityName = new(
            @"^\$(.+)_name;$",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
            regexTimeout);

        private static readonly Regex moduleName = new(
            @"^Hpt_|^Int_|(?<=_)Armour_",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
            regexTimeout);

        internal static bool isCompanionEvent(string? eventName)
        {
            return eventName != null && companionEvents.Contains(eventName);
        }

        internal static bool isValidStarPosition(string? systemName, double[]? starPosition)
        {
            if (starPosition is not { Length: 3 }
                || starPosition.Any(value => !double.IsFinite(value)))
            {
                return false;
            }

            // [0, 0, 0] is only valid for Sol; elsewhere it is an uninitialized placeholder (GEN-032).
            if (starPosition[0] == 0
                && starPosition[1] == 0
                && starPosition[2] == 0
                && !string.Equals(systemName, "Sol", StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }

        internal static EddnLocationContext? getLocation(JObject raw)
        {
            ArgumentNullException.ThrowIfNull(raw);

            var eventName = raw.Value<string>("event");
            if (eventName is not ("Location" or "FSDJump" or "CarrierJump"))
                return null;

            var systemName = raw.Value<string>("StarSystem");
            if (string.IsNullOrWhiteSpace(systemName)
                || !tryReadPositiveInt64(raw["SystemAddress"], out var systemAddress)
                || !tryGetValidStarPosition(raw["StarPos"], systemName, out var starPosition))
            {
                return null;
            }

            return new EddnLocationContext(
                systemName,
                systemAddress,
                starPosition!);
        }

        internal static bool tryBuildJournal(
            JObject raw,
            EddnMessageContext context,
            out EddnPreparedMessage? prepared,
            out string reason)
        {
            ArgumentNullException.ThrowIfNull(raw);
            ArgumentNullException.ThrowIfNull(context);

            prepared = null;
            var eventName = raw.Value<string>("event");
            if (string.IsNullOrWhiteSpace(eventName))
            {
                reason = "the journal event name was missing";
                return false;
            }

            if (!tryValidateMarketId(raw, requirePersistentMarket: false, out reason))
                return fail(reason, out prepared, out reason);

            if (genericEvents.Contains(eventName))
                return tryBuildGenericJournal(raw, context, out prepared, out reason);

            JObject? message;
            string schema;
            switch (eventName)
            {
                case "CodexEntry":
                    schema = "codexentry/1";
                    if (!hasMatchingLocation(raw, context, "System"))
                        return fail("the event did not match the tracked system", out prepared, out reason);
                    message = select(raw,
                        "timestamp", "event", "System", "SystemAddress", "EntryID", "Name",
                        "Region", "Category", "Latitude", "Longitude", "SubCategory",
                        "NearestDestination", "VoucherAmount", "Traits", "BodyID", "BodyName");
                    removeBlankString(message, "BodyName");
                    removeInvalidOptionalLatLong(message);
                    message["StarPos"] = position(context.location!);
                    addFlags(message, context);

                    var bodyNamesAgree = hasMatchingBodyNames(context);
                    if (!message.ContainsKey("BodyName")
                        && !string.IsNullOrWhiteSpace(context.statusBodyName)
                        && (!message.ContainsKey("BodyID")
                            || (bodyNamesAgree && message.Value<int?>("BodyID") == context.trackedBodyId)))
                    {
                        message["BodyName"] = context.statusBodyName;
                    }
                    if (!message.ContainsKey("BodyID")
                        && context.trackedBodyId.HasValue
                        && bodyNamesAgree
                        && (!message.ContainsKey("BodyName")
                            || string.Equals(
                                message.Value<string>("BodyName"),
                                context.statusBodyName,
                                StringComparison.Ordinal)))
                    {
                        message["BodyID"] = context.trackedBodyId.Value;
                    }
                    break;

                case "ScanOrganic":
                    schema = "scanorganic/1";
                    var bodyId = raw.Value<int?>("BodyID") ?? raw.Value<int?>("Body");
                    if (!hasMatchingLocation(raw, context, raw.ContainsKey("StarSystem") ? "StarSystem" : null)
                        || bodyId is not >= 0
                        || raw.Value<string>("ScanType") is not ("Log" or "Sample")
                        || raw["Genus"]?.Type != JTokenType.String
                        || raw["Species"]?.Type != JTokenType.String)
                    {
                        return fail("the organic scan lacked matching location or supported sampling evidence", out prepared, out reason);
                    }
                    message = select(raw,
                        "timestamp", "event", "ScanType", "Genus", "Species", "Variant",
                        "SystemAddress", "BodyName");
                    removeBlankString(message, "BodyName");
                    removeBlankString(message, "Variant");
                    message["StarSystem"] = context.location!.systemName;
                    message["StarPos"] = position(context.location);
                    message["BodyID"] = bodyId.Value;
                    if (hasMatchingBodyNames(context)
                        && context.trackedBodyId == bodyId
                        && (!message.ContainsKey("BodyName")
                            || string.Equals(message.Value<string>("BodyName"), context.statusBodyName, StringComparison.Ordinal)))
                    {
                        message["BodyName"] ??= context.statusBodyName;
                        addSurfaceCoordinates(message, context.status, getEventTimestamp(raw));
                    }
                    addFlags(message, context);
                    break;

                case "ApproachSettlement":
                    schema = "approachsettlement/1";
                    if (!hasMatchingLocation(raw, context))
                        return fail("the event did not match the tracked system", out prepared, out reason);
                    message = select(raw,
                        "timestamp", "event", "SystemAddress", "Name", "MarketID", "BodyID",
                        "BodyName", "Latitude", "Longitude", "StationGovernment",
                        "StationAllegiance", "StationEconomies", "StationFaction",
                        "StationServices", "StationEconomy");
                    if (!hasValidRequiredLatLong(message))
                        return fail("ApproachSettlement coordinates were missing or out of range", out prepared, out reason);
                    message["StarSystem"] = context.location!.systemName;
                    message["StarPos"] = position(context.location);
                    addFlags(message, context);
                    break;

                case "DockingDenied":
                    schema = "dockingdenied/1";
                    message = select(raw,
                        "timestamp", "event", "MarketID", "StationName", "StationType", "Reason");
                    addFlags(message, context);
                    break;

                case "DockingGranted":
                    schema = "dockinggranted/1";
                    message = select(raw,
                        "timestamp", "event", "MarketID", "StationName", "StationType", "LandingPad");
                    addFlags(message, context);
                    break;

                case "FSSAllBodiesFound":
                    schema = "fssallbodiesfound/1";
                    if (!hasMatchingLocation(raw, context, "SystemName"))
                        return fail("the event did not match the tracked system", out prepared, out reason);
                    message = select(raw,
                        "timestamp", "event", "SystemName", "SystemAddress", "Count");
                    message["StarPos"] = position(context.location!);
                    addFlags(message, context);
                    break;

                case "FSSBodySignals":
                    schema = "fssbodysignals/1";
                    if (!hasMatchingLocation(raw, context))
                        return fail("the event did not match the tracked system", out prepared, out reason);
                    message = select(raw,
                        "timestamp", "event", "SystemAddress", "BodyID", "BodyName", "Signals");
                    message["StarSystem"] = context.location!.systemName;
                    message["StarPos"] = position(context.location);
                    addFlags(message, context);
                    break;

                case "FSSDiscoveryScan":
                    schema = "fssdiscoveryscan/1";
                    if (!hasMatchingLocation(raw, context, "SystemName"))
                        return fail("the event did not match the tracked system", out prepared, out reason);
                    message = select(raw,
                        "timestamp", "event", "SystemName", "SystemAddress", "BodyCount", "NonBodyCount");
                    message["StarPos"] = position(context.location!);
                    addFlags(message, context);
                    break;

                case "NavBeaconScan":
                    schema = "navbeaconscan/1";
                    if (!hasMatchingLocation(raw, context))
                        return fail("the event did not match the tracked system", out prepared, out reason);
                    message = select(raw,
                        "timestamp", "event", "SystemAddress", "NumBodies");
                    message["StarSystem"] = context.location!.systemName;
                    message["StarPos"] = position(context.location);
                    addFlags(message, context);
                    break;

                case "ScanBaryCentre":
                    schema = "scanbarycentre/1";
                    if (!hasMatchingLocation(raw, context, "StarSystem"))
                        return fail("the event did not match the tracked system", out prepared, out reason);
                    message = select(raw,
                        "timestamp", "event", "StarSystem", "SystemAddress", "BodyID",
                        "SemiMajorAxis", "Eccentricity", "OrbitalInclination", "Periapsis",
                        "OrbitalPeriod", "AscendingNode", "MeanAnomaly");
                    message["StarPos"] = position(context.location!);
                    addFlags(message, context);
                    break;

                default:
                    reason = "the event has no EDDN schema supported by SrvSurvey";
                    return false;
            }

            sanitizeToken(message);
            normalizeTimestampToUtc(message);
            if (eventName == "CodexEntry"
                && !hasValidCodexStrings(message, out reason))
            {
                return false;
            }
            if (!hasRequiredFields(message, eventName, out reason))
                return false;

            prepared = new EddnPreparedMessage(eventName, schemaRoot + schema, message);
            reason = string.Empty;
            return true;
        }

        internal static bool tryBuildCompanion(
            JObject companion,
            EddnMessageContext context,
            out EddnPreparedMessage? prepared,
            out string reason)
        {
            ArgumentNullException.ThrowIfNull(companion);
            ArgumentNullException.ThrowIfNull(context);

            prepared = null;
            var eventName = companion.Value<string>("event");
            if (!tryValidateMarketId(
                    companion,
                    requirePersistentMarket: eventName is "Market" or "Outfitting" or "Shipyard" or "FCMaterials",
                    out reason))
            {
                return fail(reason, out prepared, out reason);
            }

            JObject message;
            string schema;
            switch (eventName)
            {
                case "Market":
                    schema = "commodity/3";
                    message = buildCommodity(companion, context);
                    break;

                case "Outfitting":
                    message = buildOutfitting(companion, context, out var detailedModules);
                    schema = detailedModules ? "outfitting/3" : "outfitting/2";
                    break;

                case "Shipyard":
                    schema = "shipyard/2";
                    message = buildShipyard(companion, context);
                    break;

                case "FCMaterials":
                    schema = "fcmaterials_journal/1";
                    message = buildFleetCarrierMaterials(companion, context);
                    break;

                case "NavRoute":
                    schema = "navroute/1";
                    message = buildNavRoute(companion, context);
                    break;

                default:
                    reason = "the companion file event is not supported by EDDN";
                    return false;
            }

            sanitizeToken(message);
            normalizeTimestampToUtc(message);
            if (!hasRequiredFields(message, eventName, out reason))
                return false;

            prepared = new EddnPreparedMessage(eventName, schemaRoot + schema, message);
            reason = string.Empty;
            return true;
        }

        internal static bool tryBuildSignalBatch(
            IReadOnlyList<JObject> pendingSignals,
            EddnLocationContext? location,
            bool? horizons,
            bool? odyssey,
            out EddnPreparedMessage? prepared,
            out string reason,
            bool isLegacy = false)
        {
            ArgumentNullException.ThrowIfNull(pendingSignals);
            prepared = null;
            if (pendingSignals.Count == 0)
            {
                reason = "the signal batch was empty";
                return false;
            }
            if (location == null || !isValidStarPosition(location.systemName, location.starPosition))
            {
                reason = "the system location for the signal batch was unknown";
                return false;
            }

            var signals = new JArray();
            foreach (var raw in pendingSignals)
            {
                if (!tryReadPositiveInt64(raw["SystemAddress"], out var signalAddress)
                    || signalAddress != location.systemAddress
                    || raw.Value<string>("USSType") == "$USS_Type_MissionTarget;")
                {
                    continue;
                }

                var signal = select(raw,
                    "timestamp", "SignalName", "SignalType", "IsStation", "USSType",
                    "SpawningState", "SpawningFaction", "SpawningPower", "OpposingPower",
                    "ThreatLevel");
                normalizeTimestampToUtc(signal);
                if (hasValue(signal, "timestamp") && hasValue(signal, "SignalName"))
                    signals.Add(signal);
            }

            if (signals.Count == 0)
            {
                reason = "no public signals remained after filtering";
                return false;
            }

            var message = new JObject
            {
                ["event"] = "FSSSignalDiscovered",
                ["timestamp"] = signals[0]!["timestamp"]!.DeepClone(),
                ["SystemAddress"] = location.systemAddress,
                ["StarSystem"] = location.systemName,
                ["StarPos"] = position(location),
                ["signals"] = signals,
            };
            addFlags(message, new EddnMessageContext(location, horizons, odyssey, isLegacy: isLegacy));
            sanitizeToken(message);

            prepared = new EddnPreparedMessage(
                "FSSSignalDiscovered",
                schemaRoot + "fsssignaldiscovered/1",
                message);
            reason = string.Empty;
            return true;
        }

        private static bool tryBuildGenericJournal(
            JObject raw,
            EddnMessageContext context,
            out EddnPreparedMessage? prepared,
            out string reason)
        {
            prepared = null;
            var eventName = raw.Value<string>("event")!;
            if (!context.horizons.HasValue)
            {
                reason = "the journal/1 horizons expansion flag was unknown";
                return false;
            }

            if (!hasMatchingLocation(raw, context,
                    eventName is "FSDJump" or "CarrierJump" or "Location" or "Docked" or "Scan"
                        ? "StarSystem"
                        : null))
            {
                reason = "the event did not match the tracked system";
                return false;
            }

            var message = new JObject(raw);
            remove(message, journalDisallowedKeys);
            removeFactionPersonalData(message);
            sanitizeToken(message, stripPersonalData: true);
            if (eventName == "Docked"
                && !message.ContainsKey("Body")
                && context.trackedBodyType == "Planet"
                && !string.IsNullOrWhiteSpace(context.trackedBodyName))
            {
                message["Body"] = context.trackedBodyName;
                message["BodyType"] = "Planet";
            }

            if (!hasValue(message, "StarSystem"))
                message["StarSystem"] = context.location!.systemName;
            if (!tryGetValidStarPosition(message["StarPos"], message.Value<string>("StarSystem"), out _))
                message["StarPos"] = position(context.location!);
            addFlags(message, context);
            normalizeTimestampToUtc(message);
            if (!hasRequiredFields(message, eventName, out reason))
                return false;

            prepared = new EddnPreparedMessage(
                eventName,
                schemaRoot + "journal/1",
                message);
            reason = string.Empty;
            return true;
        }

        private static JObject buildCommodity(JObject source, EddnMessageContext context)
        {
            var commodities = new List<JObject>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in source["Items"] as JArray ?? [])
            {
                if (item is not JObject commodity
                    || commodity.Value<string>("Category")?.Contains(
                        "NonMarketable",
                        StringComparison.OrdinalIgnoreCase) == true
                    || !string.IsNullOrWhiteSpace(commodity.Value<string>("Legality")))
                {
                    continue;
                }

                var name = canonicalCommodity(commodity.Value<string>("Name"));
                if (string.IsNullOrWhiteSpace(name)
                    || name.Equals("drones", StringComparison.OrdinalIgnoreCase)
                    || !seenNames.Add(name))
                {
                    continue;
                }
                var output = new JObject
                {
                    ["name"] = name,
                    ["meanPrice"] = commodity.Value<int?>("MeanPrice"),
                    ["buyPrice"] = commodity.Value<int?>("BuyPrice"),
                    ["stock"] = commodity.Value<int?>("Stock"),
                    ["stockBracket"] = commodity["StockBracket"]?.DeepClone(),
                    ["sellPrice"] = commodity.Value<int?>("SellPrice"),
                    ["demand"] = commodity.Value<int?>("Demand"),
                    ["demandBracket"] = commodity["DemandBracket"]?.DeepClone(),
                };
                if (!hasValue(output, "name")
                    || !hasValue(output, "meanPrice")
                    || !hasValue(output, "buyPrice")
                    || !hasValue(output, "stock")
                    || !hasValue(output, "sellPrice")
                    || !hasValue(output, "demand")
                    || !isValidBracket(output["stockBracket"])
                    || !isValidBracket(output["demandBracket"]))
                {
                    seenNames.Remove(name);
                    continue;
                }
                var statusFlags = new JArray();
                foreach (var flag in new[] { "Producer", "Consumer", "Rare" })
                    if (commodity.Value<bool?>(flag) == true) statusFlags.Add(flag);
                if (statusFlags.Count > 0) output["statusFlags"] = statusFlags;
                commodities.Add(output);
            }

            var sorted = new JArray(commodities.OrderBy(
                item => item.Value<string>("name"),
                StringComparer.Ordinal));
            var message = new JObject
            {
                ["systemName"] = source.Value<string>("StarSystem"),
                ["stationName"] = source.Value<string>("StationName"),
                ["stationType"] = source.Value<string>("StationType"),
                ["marketId"] = source.Value<long?>("MarketID"),
                ["timestamp"] = source["timestamp"]?.DeepClone(),
                ["commodities"] = sorted,
            };
            var access = source.Value<string>("CarrierDockingAccess");
            if (!string.IsNullOrWhiteSpace(access))
                message["carrierDockingAccess"] = access;
            addFlags(message, context);
            return message;
        }

        private static JObject buildOutfitting(
            JObject source,
            EddnMessageContext context,
            out bool detailedModules)
        {
            var modules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var details = new Dictionary<long, JObject>();
            var completeDetails = true;
            foreach (var item in source["Items"] as JArray ?? [])
            {
                if (item is not JObject module) continue;
                var name = module.Value<string>("Name");
                var sku = module.Value<string>("sku") ?? module.Value<string>("SKU");
                if (string.IsNullOrWhiteSpace(name)
                    || !moduleName.IsMatch(name)
                    || name.Equals("Int_PlanetApproachSuite", StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(sku)
                        && !sku.Equals(horizonsSku, StringComparison.Ordinal)))
                {
                    continue;
                }
                modules.Add(normalizeModuleName(name));
                if (tryGetModuleDetails(module, out var id, out var detail))
                    details.TryAdd(id, detail!);
                else
                    completeDetails = false;
            }

            detailedModules = completeDetails && details.Count > 0;
            var message = new JObject
            {
                ["systemName"] = source.Value<string>("StarSystem"),
                ["stationName"] = source.Value<string>("StationName"),
                ["marketId"] = source.Value<long?>("MarketID"),
                ["timestamp"] = source["timestamp"]?.DeepClone(),
                ["modules"] = detailedModules
                    ? new JArray(details.Values
                        .OrderBy(value => value.Value<string>("Name"), StringComparer.Ordinal)
                        .ThenBy(value => value.Value<long>("id")))
                    : new JArray(modules.OrderBy(value => value, StringComparer.Ordinal)),
            };
            addFlags(
                message,
                context with { horizons = source.Value<bool?>("Horizons") ?? context.horizons },
                allowOdysseyWithoutHorizons: true);
            return message;
        }

        private static bool tryGetModuleDetails(JObject module, out long id, out JObject? detail)
        {
            id = 0;
            detail = null;
            var coins = module["BuyMercCoinsPrice"];
            if (module["id"]?.Type != JTokenType.Integer
                || module["BuyPrice"]?.Type != JTokenType.Integer
                || (coins != null && coins.Type != JTokenType.Integer))
            {
                return false;
            }

            id = module.Value<long>("id");
            if (id <= 0
                || module.Value<long>("BuyPrice") < 0
                || (coins?.Value<long>() ?? 0) < 0)
            {
                return false;
            }

            detail = select(module, "id", "Name", "BuyPrice", "BuyMercCoinsPrice");
            detail["Name"] = normalizeModuleName(module.Value<string>("Name")!);
            detail["BuyMercCoinsPrice"] ??= 0;
            return true;
        }

        internal static MarketIdInfo readMarketId(JObject source)
        {
            var token = source["MarketID"] ?? source["marketId"];
            if (token == null || token.Type == JTokenType.Null)
                return new MarketIdInfo(MarketIdStatus.Missing);

            if (!tryReadInt64(token, out var value, out var isUInt64Max))
                return new MarketIdInfo(MarketIdStatus.Invalid);

            return isUInt64Max
                ? new MarketIdInfo(MarketIdStatus.NoMarketSentinel)
                : new MarketIdInfo(MarketIdStatus.Valid, value);
        }

        private static bool tryValidateMarketId(
            JObject source,
            bool requirePersistentMarket,
            out string reason)
        {
            var marketId = readMarketId(source);
            switch (marketId.status)
            {
                case MarketIdStatus.Missing:
                    reason = string.Empty;
                    return true;
                case MarketIdStatus.NoMarketSentinel:
                    reason = requirePersistentMarket ? invalidMarketIdReason : string.Empty;
                    return !requirePersistentMarket;
                case MarketIdStatus.Valid when marketId.value is >= temporaryMarketIdMin and <= temporaryMarketIdMax:
                    reason = temporaryStationReason;
                    return false;
                case MarketIdStatus.Valid when marketId.value >= temporaryMarketIdMin:
                    reason = string.Empty;
                    return true;
                default:
                    reason = invalidMarketIdReason;
                    return false;
            }
        }

        internal static DateTimeOffset? getEventTimestamp(JObject source) =>
            tryParseTimestampToken(source["timestamp"], out var timestamp)
                ? timestamp
                : null;

        private static bool hasMatchingBodyNames(EddnMessageContext context) =>
            !string.IsNullOrWhiteSpace(context.statusBodyName)
            && string.Equals(context.statusBodyName, context.trackedBodyName, StringComparison.Ordinal);

        private static void addSurfaceCoordinates(
            JObject message,
            EddnStatusSnapshot? status,
            DateTimeOffset? eventTimestamp)
        {
            if (status != null
                && eventTimestamp.HasValue
                && status.timestamp == eventTimestamp
                && status.hasLatLong
                && isValidLatLong(status.latitude, status.longitude))
            {
                message["Latitude"] = status.latitude;
                message["Longitude"] = status.longitude;
            }
        }

        private static JObject buildShipyard(JObject source, EddnMessageContext context)
        {
            var ships = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var priceList = source["PriceList"] as JArray ?? source["Pricelist"] as JArray ?? [];
            foreach (var item in priceList)
            {
                if (item is not JObject ship) continue;
                var type = ship.Value<string>("ShipType");
                if (!string.IsNullOrWhiteSpace(type)) ships.Add(type);
            }

            var message = new JObject
            {
                ["systemName"] = source.Value<string>("StarSystem"),
                ["stationName"] = source.Value<string>("StationName"),
                ["marketId"] = source.Value<long?>("MarketID"),
                ["timestamp"] = source["timestamp"]?.DeepClone(),
                ["ships"] = new JArray(ships.OrderBy(value => value, StringComparer.Ordinal)),
            };
            if (source.Value<bool?>("AllowCobraMkIV") is bool allowCobra)
                message["allowCobraMkIV"] = allowCobra;
            addFlags(
                message,
                context with { horizons = source.Value<bool?>("Horizons") ?? context.horizons },
                allowOdysseyWithoutHorizons: true);
            return message;
        }

        private static JObject buildFleetCarrierMaterials(
            JObject source,
            EddnMessageContext context)
        {
            var items = new JArray();
            foreach (var item in source["Items"] as JArray ?? [])
            {
                if (item is not JObject material) continue;
                var output = select(material, "id", "Name", "Price", "Stock", "Demand");
                if (hasValue(output, "id")
                    && hasValue(output, "Name")
                    && hasValue(output, "Price")
                    && hasValue(output, "Stock")
                    && hasValue(output, "Demand"))
                {
                    items.Add(output);
                }
            }

            var message = select(
                source,
                "timestamp", "event", "MarketID", "CarrierName", "CarrierID");
            message["Items"] = items;
            addFlags(message, context);
            return message;
        }

        private static JObject buildNavRoute(JObject source, EddnMessageContext context)
        {
            var route = new JArray();
            long? previousAddress = null;
            foreach (var item in source["Route"] as JArray ?? [])
            {
                if (item is not JObject waypoint) continue;
                var output = select(
                    waypoint,
                    "StarSystem", "SystemAddress", "StarPos", "StarClass");
                var systemName = output.Value<string>("StarSystem");
                if (!hasValue(output, "StarSystem")
                    || !hasValue(output, "StarClass")
                    || !tryReadPositiveInt64(output["SystemAddress"], out var systemAddress)
                    || !tryGetValidStarPosition(output["StarPos"], systemName, out _))
                {
                    continue;
                }

                // Avoid repeated consecutive hops (NAV-002).
                if (previousAddress == systemAddress)
                    continue;

                previousAddress = systemAddress;
                route.Add(output);
            }

            var message = select(source, "timestamp", "event");
            message["Route"] = route;
            addFlags(message, context);
            return message;
        }

        private static bool hasMatchingLocation(
            JObject raw,
            EddnMessageContext context,
            string? systemNameField = null)
        {
            var location = context.location;
            if (location == null
                || !isValidStarPosition(location.systemName, location.starPosition)
                || !tryReadPositiveInt64(raw["SystemAddress"], out var systemAddress)
                || systemAddress != location.systemAddress)
            {
                return false;
            }

            if (systemNameField == null) return true;
            var eventName = raw.Value<string>(systemNameField);
            return !string.IsNullOrWhiteSpace(eventName)
                && eventName.Equals(location.systemName, StringComparison.Ordinal);
        }

        private static bool hasRequiredFields(
            JObject message,
            string eventName,
            out string reason)
        {
            string[] required = eventName switch
            {
                "CodexEntry" => ["timestamp", "event", "System", "StarPos", "SystemAddress", "EntryID"],
                "ScanOrganic" => ["timestamp", "event", "StarSystem", "StarPos", "SystemAddress", "ScanType", "Genus", "Species", "BodyID"],
                "ApproachSettlement" => ["timestamp", "event", "StarSystem", "StarPos", "SystemAddress", "Name", "BodyID", "BodyName", "Latitude", "Longitude"],
                "DockingDenied" => ["timestamp", "event", "MarketID", "StationName", "Reason"],
                "DockingGranted" => ["timestamp", "event", "MarketID", "StationName"],
                "FSSAllBodiesFound" => ["timestamp", "event", "SystemName", "StarPos", "SystemAddress", "Count"],
                "FSSBodySignals" => ["timestamp", "event", "StarSystem", "StarPos", "SystemAddress", "BodyID", "Signals"],
                "FSSDiscoveryScan" => ["timestamp", "event", "SystemName", "StarPos", "SystemAddress", "BodyCount", "NonBodyCount"],
                "NavBeaconScan" => ["timestamp", "event", "StarSystem", "StarPos", "SystemAddress", "NumBodies"],
                "ScanBaryCentre" => ["timestamp", "event", "StarSystem", "StarPos", "SystemAddress", "BodyID"],
                "Market" => ["systemName", "stationName", "marketId", "timestamp", "commodities"],
                "Outfitting" => ["systemName", "stationName", "marketId", "timestamp", "modules"],
                "Shipyard" => ["systemName", "stationName", "marketId", "timestamp", "ships"],
                "FCMaterials" => ["timestamp", "event", "MarketID", "CarrierName", "CarrierID", "Items"],
                "NavRoute" => ["timestamp", "event", "Route"],
                _ when genericEvents.Contains(eventName) => ["timestamp", "event", "StarSystem", "StarPos", "SystemAddress"],
                _ => [],
            };

            var missing = required.Where(name => !hasValue(message, name)).ToArray();
            if (missing.Length > 0)
            {
                reason = "required field(s) were missing: " + string.Join(", ", missing);
                return false;
            }

            if (eventName is "Outfitting" or "Shipyard" or "NavRoute" or "FSSBodySignals"
                && message[required.Last()] is JArray array
                && array.Count == 0)
            {
                reason = $"{required.Last()} was empty";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        private static bool hasValidCodexStrings(JObject message, out string reason)
        {
            foreach (var field in new[] { "System", "Name", "Region", "Category", "SubCategory" })
            {
                if (message[field]?.Type == JTokenType.String
                    && string.IsNullOrWhiteSpace(message.Value<string>(field)))
                {
                    reason = $"{field} was empty";
                    return false;
                }
            }

            if (message["Traits"] is JArray traits
                && traits.Any(value => value.Type != JTokenType.String
                    || string.IsNullOrWhiteSpace(value.Value<string>())))
            {
                reason = "Traits contained an empty or non-string value";
                return false;
            }

            reason = string.Empty;
            return true;
        }

        private static bool hasValue(JObject obj, string name)
        {
            var value = obj[name];
            return value != null
                && value.Type != JTokenType.Null
                && (value.Type != JTokenType.String
                    || !string.IsNullOrWhiteSpace(value.Value<string>()));
        }

        private static bool isValidBracket(JToken? token)
        {
            if (token == null) return false;
            if (token.Type == JTokenType.String)
                return token.Value<string>() == string.Empty;
            return tryReadInt64(token, out var level, out var isUInt64Max)
                && !isUInt64Max
                && level is >= 0 and <= 3;
        }

        private static JObject select(JObject source, params string[] names)
        {
            var result = new JObject();
            foreach (var name in names)
                if (source[name] is { Type: not JTokenType.Null } value)
                    result[name] = value.DeepClone();
            sanitizeToken(result);
            return result;
        }

        private static void addFlags(
            JObject message,
            EddnMessageContext context,
            bool allowOdysseyWithoutHorizons = false)
        {
            if (context.horizons.HasValue) message["horizons"] = context.horizons.Value;
            if (!context.isLegacy
                && context.odyssey.HasValue
                && (allowOdysseyWithoutHorizons
                    || context.odyssey.Value == false
                    || context.horizons != false))
            {
                message["odyssey"] = context.odyssey.Value;
            }
        }

        private static JArray position(EddnLocationContext location)
        {
            return new JArray(location.starPosition);
        }

        private static string? canonicalCommodity(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var match = canonicalCommodityName.Match(value);
            return match.Success ? match.Groups[1].Value : value;
        }

        private static string normalizeModuleName(string value)
        {
            return moduleName.Replace(value, match =>
            {
                var lower = match.Value.ToLowerInvariant();
                return char.ToUpperInvariant(lower[0]) + lower[1..];
            });
        }

        private static void removeFactionPersonalData(JObject message)
        {
            if (message["Factions"] is not JArray factions) return;
            foreach (var faction in factions.OfType<JObject>())
                remove(faction,
                    "HappiestSystem", "HomeSystem", "MyReputation", "SquadronFaction");
        }

        private static void removeBlankString(JObject obj, string name)
        {
            if (obj[name]?.Type == JTokenType.String
                && string.IsNullOrWhiteSpace(obj.Value<string>(name)))
            {
                obj.Remove(name);
            }
        }

        private static bool isValidLatLong(double latitude, double longitude) =>
            double.IsFinite(latitude)
            && latitude is >= -90 and <= 90
            && double.IsFinite(longitude)
            && longitude is >= -180 and <= 180;

        private static bool tryReadFiniteNumber(JToken? token, out double number)
        {
            number = 0;
            if (token == null || token.Type is not (JTokenType.Float or JTokenType.Integer))
                return false;

            try
            {
                number = token.Value<double>();
                return double.IsFinite(number);
            }
            catch (Exception ex) when (ex is OverflowException or InvalidCastException or FormatException)
            {
                return false;
            }
        }

        private static bool hasValidRequiredLatLong(JObject message) =>
            tryReadFiniteNumber(message["Latitude"], out var lat)
            && tryReadFiniteNumber(message["Longitude"], out var lon)
            && isValidLatLong(lat, lon);

        private static void removeInvalidOptionalLatLong(JObject message)
        {
            var hasLat = message.ContainsKey("Latitude");
            var hasLon = message.ContainsKey("Longitude");
            if (!hasLat && !hasLon) return;

            var latValid = !hasLat
                || (tryReadFiniteNumber(message["Latitude"], out var lat) && lat is >= -90 and <= 90);
            var lonValid = !hasLon
                || (tryReadFiniteNumber(message["Longitude"], out var lon) && lon is >= -180 and <= 180);
            if (!latValid || !lonValid)
            {
                message.Remove("Latitude");
                message.Remove("Longitude");
            }
        }

        private static bool tryReadInt64(
            JToken? token,
            out long result,
            out bool isUInt64Max)
        {
            result = 0;
            isUInt64Max = false;
            if (token is not JValue value || token.Type != JTokenType.Integer)
                return false;

            switch (value.Value)
            {
                case long l:
                    result = l;
                    return true;
                case int i:
                    result = i;
                    return true;
                case ulong u when u == ulong.MaxValue:
                    isUInt64Max = true;
                    return true;
                case ulong u when u <= long.MaxValue:
                    result = (long)u;
                    return true;
                case BigInteger big when big == ulong.MaxValue:
                    isUInt64Max = true;
                    return true;
                case BigInteger big when big >= long.MinValue && big <= long.MaxValue:
                    result = (long)big;
                    return true;
                default:
                    return false;
            }
        }

        private static bool tryReadPositiveInt64(JToken? token, out long result) =>
            tryReadInt64(token, out result, out var isUInt64Max)
            && !isUInt64Max
            && result > 0;

        private static bool tryGetValidStarPosition(
            JToken? token,
            string? systemName,
            out double[]? coords)
        {
            coords = null;
            if (token is not JArray array || array.Count != 3)
                return false;

            var values = new double[3];
            for (var i = 0; i < 3; i++)
            {
                if (!tryReadFiniteNumber(array[i], out values[i]))
                    return false;
            }

            if (!isValidStarPosition(systemName, values))
                return false;

            coords = values;
            return true;
        }

        private static bool tryParseTimestampToken(JToken? token, out DateTimeOffset timestamp)
        {
            timestamp = default;
            if (token == null || token.Type == JTokenType.Null)
                return false;

            if (token is JValue value)
            {
                if (value.Value is DateTime dt)
                {
                    timestamp = dt.Kind == DateTimeKind.Local
                        ? new DateTimeOffset(dt.ToUniversalTime())
                        : new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
                    return true;
                }

                if (value.Value is DateTimeOffset dto)
                {
                    timestamp = dto.ToUniversalTime();
                    return true;
                }
            }

            return token.Type == JTokenType.String
                && DateTimeOffset.TryParse(
                    token.Value<string>(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out timestamp);
        }

        private static void normalizeTimestampToUtc(JObject obj)
        {
            var token = obj["timestamp"];
            if (token == null || token.Type == JTokenType.Null)
                return;

            if (token.Type == JTokenType.String)
            {
                var rawText = token.Value<string>();
                if (!string.IsNullOrWhiteSpace(rawText)
                    && (rawText.EndsWith('Z')
                        || rawText.EndsWith('z')
                        || rawText.EndsWith("+00:00", StringComparison.Ordinal)))
                {
                    return;
                }
            }

            if (tryParseTimestampToken(token, out var utc))
            {
                var formatted = utc.Ticks % TimeSpan.TicksPerSecond == 0
                    ? utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
                    : utc.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);
                obj["timestamp"] = formatted;
            }
        }

        private static void remove(JObject message, params string[] names)
        {
            foreach (var name in names) message.Remove(name);
        }

        private static void sanitizeToken(JToken? token, bool stripPersonalData = false)
        {
            if (token is JObject obj)
            {
                foreach (var property in obj.Properties().ToArray())
                {
                    if (property.Value.Type == JTokenType.Null
                        || property.Name.EndsWith("_Localised", StringComparison.Ordinal)
                        || (stripPersonalData && personalDataKeys.Contains(property.Name)))
                    {
                        property.Remove();
                    }
                    else
                    {
                        sanitizeToken(property.Value, stripPersonalData);
                    }
                }
            }
            else if (token is JArray array)
            {
                foreach (var item in array.ToArray())
                {
                    if (item.Type == JTokenType.Null)
                        item.Remove();
                    else
                        sanitizeToken(item, stripPersonalData);
                }
            }
        }

        private static bool fail(
            string failure,
            out EddnPreparedMessage? prepared,
            out string reason)
        {
            prepared = null;
            reason = failure;
            return false;
        }
    }
}
