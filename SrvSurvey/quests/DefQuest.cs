using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace SrvSurvey.quests;

/// <summary> A static definition of a quest </summary>
public class DefQuest
{
    public required string id;
    public required double ver;
    public required string publisher;
    public required string title;
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public string? subTitle;
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public string? desc;

    public HashSet<string>? tags;
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public QuestDuration duration;
    /// <summary> Only show for members of these squadrons </summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public HashSet<string>? onlySquadrons;
    /// <summary> Only show for these cmdrs </summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public HashSet<string>? onlyCmdrs;
    /// <summary> Do not show in the catalog </summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public bool hidden;

    /// <summary> The ID of the chapter to run when the quest is initialized </summary>
    public required string firstChapter;
    /// <summary> All potential objectives </summary>
    public Dictionary<string, string> objectives = [];
    /// <summary> A map of arbitrary ID to display-strings. (One day this would be extended to support multi-languages) </summary>
    public Dictionary<string, string> strings = [];
    /// <summary> All potential messages </summary>
    public List<DefMsg> msgs = [];
    /// <summary> A map of chapter IDs to their script code </summary>
    public Dictionary<string, string> chapters = [];
    /// <summary> A map of asset file names (eg: images) to the SHA-256 hash of their contents </summary>
    public Dictionary<string, string> assets = [];

    /// <summary> The largest allowed size of any single asset file </summary>
    public const int maxAssetBytes = 2 * 1024 * 1024;

    /// <summary> The quest platform version of the client that published this quest (set automatically when publishing). Missing (0) is treated as 1 </summary>
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
    public int platformVersion;

    /// <summary> The quest platform version this build supports. Increment this whenever quests gain abilities older builds cannot handle </summary>
    public const int currentPlatformVersion = 2;

    /// <summary> True if this build can play quests published at the given platform version </summary>
    public static bool isSupportedVersion(int platformVersion) => Math.Max(1, platformVersion) <= currentPlatformVersion;

    [JsonIgnore] public bool isSupported => isSupportedVersion(platformVersion);

    public override string ToString()
    {
        return $"quest:{id} '{title}'";
    }

    public static Dictionary<QuestDuration, string> mapQuestDuration = new()
    {
        { QuestDuration.Unknown , "No value specified" },
        { QuestDuration.Short , "Within an evening" },
        { QuestDuration.Medium , "Needs a few days" },
        { QuestDuration.Long , "Might be a week or two" },
        { QuestDuration.Extended , "It may never end" },
    };

    public bool equals(DefQuest? other)
    {
        return this.publisher == other?.publisher && this.id == other?.id;
    }
}

[JsonConverter(typeof(StringEnumConverter))]
public enum QuestDuration
{
    Unknown,
    Short,
    Medium,
    Long,
    Extended
}
