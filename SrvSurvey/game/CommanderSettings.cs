using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using SrvSurvey.plotters;
using SrvSurvey.units;
using System.Diagnostics;

namespace SrvSurvey.game
{
    class CommanderSettings : Data
    {
        #region static loading and caching code

        private static readonly Dictionary<string, CommanderSettings> cache = new();

        public static CommanderSettings Load(string fid, bool isOdyssey, string? commanderName, bool noCache = false)
        {
            // use cache entry if present
            if (cache.TryGetValue(fid, out CommanderSettings? value))
                return value;

            var mode = isOdyssey ? "live" : "legacy";
            var filepath = Path.Combine(Program.dataFolder, $"{fid}-{mode}.json");

            var data = Data.Load<CommanderSettings>(filepath) ?? new CommanderSettings()
            {
                filepath = filepath,
                commander = commanderName!,
                fid = fid,
                isOdyssey = isOdyssey,
            };

            // save an update if Commander name has changed
            if (commanderName != null && data.commander != commanderName)
            {
                Game.log($"Updating CommanderSettings cmdr: {data.commander} => {commanderName}");
                data.commander = commanderName;
                data.Save();
            }

            // and cache?
            if (!noCache && commanderName != null) cache[fid] = data;

            return data;
        }

        public static string currentOrLastFid
        {
            get => Game.activeGame?.cmdr?.fid ?? Game.settings.lastFid!;
        }

        public static string? currentOrLastCmdrName
        {
            get => Game.activeGame?.cmdr?.commander ?? Game.settings.lastCommander;
        }

        public static CommanderSettings? LoadCurrentOrLast(bool throwIfMissing = false)
        {
            // use cmdr from active game if possible
            var cmdr = Game.activeGame?.cmdr;

            // honour the preferred cmdr setting?
            if (cmdr == null && !string.IsNullOrEmpty(Game.settings.preferredCommander))
            {
                var fid = CommanderSettings.getAllCmdrs().FirstOrDefault(_ => _.Value == Game.settings.preferredCommander).Key;
                cmdr = CommanderSettings.Load(fid, true, Game.settings.preferredCommander, true);
            }

            // otherwise load the last active cmdr
            if (cmdr == null && Game.settings.lastCommander != null && Game.settings.lastFid != null)
                cmdr = CommanderSettings.Load(Game.settings.lastFid, true, Game.settings.lastCommander, true);

            if (throwIfMissing && cmdr == null)
                throw new Exception("You must use SrvSurvey at least once before this will work");

            return cmdr;
        }

        /// <summary>
        /// Returns a dictionary of FID to cmdr name 
        /// </summary>
        public static Dictionary<string, string> getAllCmdrs()
        {
            var cmdrs = new Dictionary<string, string>();
            var files = Directory.GetFiles(Program.dataFolder, "F*-live.json");

            if (files.Length == 0)
            {
                // if we have zero files, try seeding them from journals and try reading again
                seedCommanderSettings();
                files = Directory.GetFiles(Program.dataFolder, "F*-live.json");
            }

            foreach (var file in files)
            {
                var cmdr = JsonConvert.DeserializeObject<CommanderSettings>(File.ReadAllText(file));
                if (!string.IsNullOrWhiteSpace(cmdr?.commander))
                    cmdrs.Add(cmdr.fid, cmdr.commander);
            }

            return cmdrs;
        }

        public CommanderCodex loadCodex()
        {
            return CommanderCodex.Load(this.fid, this.commander);
        }

        /// <summary>
        /// Seeds Commander settings by opening the newest Journal files
        /// </summary>
        private static void seedCommanderSettings()
        {
            if (!Directory.Exists(Game.settings.watchedJournalFolder)) return;

            var journalFiles = new DirectoryInfo(Game.settings.watchedJournalFolder)
                .EnumerateFiles("*.log", SearchOption.TopDirectoryOnly)
                .OrderByDescending(_ => _.LastWriteTimeUtc)
                .Select(_ => _.FullName)
                .ToList();

            if (journalFiles.Count == 0) return;

            journalFiles.Find((filepath) =>
            {
                var journal = new JournalFile(filepath);
                if (!journal.isLegacy && !string.IsNullOrEmpty(journal.cmdrName) && !string.IsNullOrEmpty(journal.cmdrFid))
                {
                    // create and save settings for this Cmdr
                    var cmdrSettings = CommanderSettings.Load(journal.cmdrFid, !journal.isLegacy, journal.cmdrName);
                    cmdrSettings.Save();
                    return true;
                }
                return false;
            });
        }

        #endregion

        #region data members

        public string fid;
        public string commander;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate)]
        public string? rccApiKey;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate)]
        public string? inaraApiKey;
        public bool isOdyssey;

        /// <summary> The filename of the active journey </summary>
        public string? activeJourney;

        /// <summary>
        /// The name of the current star system, or body if we are close to one.
        /// </summary>
        public string lastSystemLocation;

        public string currentSystem;
        public long currentSystemAddress;
        public string? currentBody;
        public int currentBodyId;
        public decimal currentBodyRadius;
        public double[] starPos;
        public string galacticRegion = "$Codex_RegionName_18;"; // default to Inner Orion Spur
        public long currentMarketId;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate)]
        public List<FCJumpData>? fcJumpTime;

        public string? lastOrganicScan;
        public BioScan? scanOne;
        public BioScan? scanTwo;
        public long organicRewards;

        public long explRewards;
        public double distanceTravelled;
        public int countJumps;
        public int countScans;
        public int countDSS;
        public int countLanded;

        /// <summary>
        /// The heading of the ship when we last touched down, or docked
        /// </summary>
        public decimal lastTouchdownHeading = -1;
        /// <summary>
        /// The location of the ship when we last touched down, or docked
        /// </summary>
        public LatLong2? lastTouchdownLocation;

        public bool migratedNonSystemDataOrganics = false;
        public bool migratedScannedOrganicsInEntryId = false;

        // spherical searching
        public SphereLimit sphereLimit = new SphereLimit();

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate)]
        public List<ScannedOrganic> scannedOrganics; // retire?

        /// <summary>
        /// A HashSet of union strings of "{systemAddress}_{bodyId}_{entryId}". Used to efficiently track final scans of bio signals, that can be undone upon death.
        /// </summary>
        public HashSet<string> scannedBioEntryIds = new HashSet<string>();

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate)]
        public Dictionary<string, List<LatLong2>>? trackTargets; // retire?

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate)]
        public List<TrackMassacre>? trackMassacres;

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.IgnoreAndPopulate)]
        public BoxelSearch? boxelSearch;

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
        public int countRadicoidaUnica;

        [JsonProperty(NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore)]
        public Dictionary<string, long>? explRewardsBySystem;

        #endregion

        public void applyExplReward(long reward, string reason, string systemName)
        {
            Game.log($"Gained: +{reward.ToString("N0")} for {reason}");
            this.explRewards += reward;

            if (!string.IsNullOrWhiteSpace(systemName))
            {
                this.explRewardsBySystem ??= new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                var trackedName = this.explRewardsBySystem.Keys.FirstOrDefault(name =>
                    name.like(systemName)) ?? systemName;
                this.explRewardsBySystem[trackedName] = this.explRewardsBySystem.GetValueOrDefault(trackedName) + reward;
            }

            PlotBase2.renderAll(Game.activeGame);
            this.Save();
        }

        public void removeSoldExplorationData(IEnumerable<string> systemNames, string eventName)
        {
            if (this.explRewardsBySystem == null || this.explRewardsBySystem.Count == 0)
                return;

            var soldSystemNames = systemNames
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (soldSystemNames.Count == 0)
                return;

            long removedRewards = 0;
            var matchedSystems = 0;
            foreach (var soldSystemName in soldSystemNames)
            {
                var trackedName = this.explRewardsBySystem.Keys.FirstOrDefault(name =>
                    name.like(soldSystemName));
                if (trackedName == null || !this.explRewardsBySystem.Remove(trackedName, out var systemRewards))
                    continue;

                removedRewards += systemRewards;
                matchedSystems++;
            }

            if (matchedSystems == 0)
                return;

            var deductedRewards = Math.Min(this.explRewards, removedRewards);
            this.explRewards -= deductedRewards;
            if (this.explRewardsBySystem.Count == 0)
                this.explRewardsBySystem = null;

            Game.log($"{eventName}: removed {deductedRewards.ToString("N0")} estimated exploration credits for {matchedSystems} sold system(s).");
            this.Save();
            Game.activeGame?.fireUpdate(true);
        }

        public void setMarketId(long newMarketId, string text)
        {
            Game.log($"setMarketId: {newMarketId} ({text})");
            this.currentMarketId = newMarketId;
            this.Save();
        }

        public void setTouchdown(LatLong2? location, decimal heading)
        {
            this.lastTouchdownLocation = location;
            this.lastTouchdownHeading = heading;
            this.Save();
        }

        public void clearTouchdown()
        {
            this.setTouchdown(null, -1);
        }

        public void setGalacticRegion(StarPos starPos)
        {
            var region = EliteDangerousRegionMap.RegionMap.FindRegion(starPos.x, starPos.y, starPos.z);
            if (region == null) return;

            var regionId = GalacticRegions.getNameFromIdx(region.Id);

            if (this.galacticRegion != regionId)
            {
                Game.log($"Congratulations for entering: {region.Name} ({regionId})");
                this.galacticRegion = regionId;
            }
        }

        /// <summary>
        /// Progress against Ram Tah Mission #1: Decode the Ruins
        /// </summary>
        public HashSet<string> decodeTheRuins = new HashSet<string>();
        public TahMissionStatus decodeTheRuinsMissionActive = TahMissionStatus.NotStarted;

        /// <summary>
        /// Progress against Ram Tah Mission #2: Decode the Ancient Logs
        /// </summary>
        public HashSet<string> decodeTheLogs = new HashSet<string>();
        public TahMissionStatus decodeTheLogsMissionActive = TahMissionStatus.NotStarted;

        public long reCalcOrganicRewards()
        {
            var newTotal = this.scannedBioEntryIds.Sum(_ =>
            {
                var parts = _.Split('_');
                var reward = parts.Length > 3 ? long.Parse(parts[3]) : 0;
                return parts.Length > 4 && parts[4] == bool.FalseString ? reward : reward * 5;
            });
            Game.log($"reCalcOrganicRewards: updated to: {newTotal.ToString("N0")}, was: {this.organicRewards.ToString("N0")}");
            this.organicRewards = newTotal;
            return this.organicRewards;
        }

        [JsonIgnore]
        public bool ramTahActive { get => this.decodeTheRuinsMissionActive == TahMissionStatus.Active || this.decodeTheLogsMissionActive == TahMissionStatus.Active; }

        #region massacre missions

        public void addMassacreMission(MissionAccepted entry)
        {
            if (!TrackMassacre.validMissionNames.Contains(entry.Name)) return;

            // skip if we already have this missionId
            if (this.trackMassacres?.Any(m => m.missionId == entry.MissionID) == true) return;

            Game.log($"Tracking new mission: {entry.KillCount} kills of {entry.TargetFaction} for {entry.Faction} (#{entry.MissionID})");

            this.trackMassacres ??= new();
            this.trackMassacres.Add(new TrackMassacre(entry));
            this.Save();

            Game.activeGame?.fireUpdate();
        }

        public void removeMassacreMission(long missionId, string verb)
        {
            if (this.trackMassacres == null) return;

            var mission = this.trackMassacres.Find(m => m.missionId == missionId);
            if (mission != null)
            {
                Game.log($"{verb} massacre mission: kill {mission.killCount} {mission.targetFaction} for {mission.missionGiver} (#{mission.missionId})");

                this.trackMassacres.Remove(mission);
                if (this.trackMassacres.Count == 0) this.trackMassacres = null;
                this.Save();

                Game.activeGame?.fireUpdate();
            }
        }

        public void trackBounty(Bounty bounty)
        {
            if (this.trackMassacres == null) return;

            var missionGivers = new HashSet<string>();
            var dirty = false;

            foreach (var mission in this.trackMassacres)
            {
                // decrement each tracked massacre who wants this faction killed, and we didn't already count one against that mission giver yet
                if (mission.targetFaction == bounty.VictimFaction && mission.remaining > 0 && !missionGivers.Contains(mission.missionGiver) && !mission.expired)
                {
                    mission.remaining--;
                    Game.log($"Massacre kill of '{mission.targetFaction}' ({bounty.PilotName_Localised}) for '{mission.missionGiver}', remaining: {mission.remaining} of {mission.killCount} (#{mission.missionId})");
                    missionGivers.Add(mission.missionGiver);
                    dirty = true;
                }
            }

            if (dirty)
            {
                this.Save();
                PlotBase2.invalidate(nameof(PlotMassacre));
            }
        }

        #endregion

        /// <summary> Returns a StarPos populated for the cmdr's current system </summary>
        public StarPos getCurrentStarPos()
        {
            return new StarPos(this.starPos, this.currentSystem, this.currentSystemAddress);
        }

        /// <summary> Returns a StarRef populated for the cmdr's current system </summary>
        public StarRef getCurrentStarRef()
        {
            return new StarRef(this.starPos, this.currentSystem, this.currentSystemAddress);
        }

        /// <summary> Returns a Boxel populated for the cmdr's current system </summary>
        public Boxel getCurrentBoxel()
        {
            var bx = Boxel.parse(this.currentSystemAddress, this.currentSystem);
            if (bx == null)
            {
                Game.log($"Why no Boxel from: {this.currentSystemAddress} / {this.currentSystem} ?");
                Debugger.Break();
            }
            return bx!;
        }

        public CommanderJourney? loadActiveJourney()
        {
            if (this.activeJourney == null)
                return null;

            var journey = CommanderJourney.Load(this.fid, this.activeJourney);

            if (journey == null)
            {
                // we lost the file?
                Game.log($"Journey file not found: {activeJourney}");
                activeJourney = null;
                this.Save();
            }

            return journey;
        }

        [JsonIgnore]
        public FollowRoute route
        {
            get
            {
                if (this._followRoute == null)
                    this._followRoute = FollowRoute.Load(this.fid);

                return this._followRoute;
            }
        }
        private FollowRoute? _followRoute;
    }

    internal class SphereLimit
    {
        public bool active = false;
        public string? centerSystemName = null!;
        public double[]? centerStarPos = null!;
        public double radius = 100;
    }

    internal class TrackTargets
    {
        public string bodyName;
        public Dictionary<string, LatLong2> targets = new Dictionary<string, LatLong2>();
    }

    [JsonConverter(typeof(StringEnumConverter))]
    internal enum TahMissionStatus
    {
        NotStarted,
        Active,
        Complete,
    }

    public class FCJumpData
    {
        public string name;
        public long marketID;
        public DateTimeOffset start;
        public DateTimeOffset end;
        public bool cooldown;
    }
}
