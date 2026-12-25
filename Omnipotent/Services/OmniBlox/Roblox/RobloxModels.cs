namespace Omnipotent.Services.OmniBlox.Roblox
{
    // ── Public (no key) ──

    /// <summary>One free model (or other asset) from the Creator Store search.</summary>
    public sealed class CreatorStoreAsset
    {
        public long AssetId { get; set; }
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public int AssetTypeId { get; set; }
        public string CategoryPath { get; set; } = "";
        public long CreatorUserId { get; set; }
        public long CreatorGroupId { get; set; }
        public string CreatorName { get; set; } = "";
        public bool CreatorVerified { get; set; }
        public long UpVotes { get; set; }
        public long DownVotes { get; set; }
        public int UpVotePercent { get; set; }
        public bool HasScripts { get; set; }
        public int ScriptCount { get; set; }
        public long Triangles { get; set; }
        public long Vertices { get; set; }
        public int MeshPartCount { get; set; }
        public int DecalCount { get; set; }
        public int AudioCount { get; set; }
        public int ToolCount { get; set; }
        public int AnimationCount { get; set; }
        public decimal PriceUsd { get; set; }
        public bool Purchasable { get; set; }
        public List<string> SubTypes { get; set; } = new();
        public DateTime? CreatedUtc { get; set; }
        public DateTime? UpdatedUtc { get; set; }

        public bool IsFree => PriceUsd == 0m;
    }

    public sealed class CreatorStoreSearchPage
    {
        public List<CreatorStoreAsset> Assets { get; set; } = new();
        public string? NextPageToken { get; set; }
        public long TotalResults { get; set; }
        public List<string> AvailableFacets { get; set; } = new();
    }

    public sealed class CreatorStoreQuery
    {
        public string Query { get; set; } = "";
        public string Category { get; set; } = "Model";
        public int PageSize { get; set; } = 50;
        public string? PageToken { get; set; }
        public bool FreeOnly { get; set; } = true;
        public bool VerifiedCreatorsOnly { get; set; }
        /// <summary>Relevance, Trending, Top, CreateTime, UpdatedTime…</summary>
        public string? SortBy { get; set; }
        public string? CategoryPath { get; set; }
        public List<string> Facets { get; set; } = new();
    }

    /// <summary>A game on one of Roblox's charts (Top Trending, Up-and-Coming, …).</summary>
    public sealed class ChartGame
    {
        public long UniverseId { get; set; }
        public long RootPlaceId { get; set; }
        public string Name { get; set; } = "";
        public long PlayerCount { get; set; }
        public long UpVotes { get; set; }
        public long DownVotes { get; set; }
        public bool IsSponsored { get; set; }
        public string Genre { get; set; } = "";
        public string ContentMaturity { get; set; } = "";
        public int Rank { get; set; }

        public double LikeRatio => UpVotes + DownVotes == 0 ? 0 : (double)UpVotes / (UpVotes + DownVotes);
    }

    public sealed class ChartSort
    {
        public string SortId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public List<ChartGame> Games { get; set; } = new();
    }

    public sealed class GameDetails
    {
        public long UniverseId { get; set; }
        public long RootPlaceId { get; set; }
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string CreatorName { get; set; } = "";
        public string CreatorType { get; set; } = "";
        public long Playing { get; set; }
        public long Visits { get; set; }
        public long Favorites { get; set; }
        public int MaxPlayers { get; set; }
        public string Genre { get; set; } = "";
        public string GenreL1 { get; set; } = "";
        public string GenreL2 { get; set; } = "";
        public DateTime? CreatedUtc { get; set; }
        public DateTime? UpdatedUtc { get; set; }
        public long UpVotes { get; set; }
        public long DownVotes { get; set; }
    }

    public sealed class ThumbnailResult
    {
        public long TargetId { get; set; }
        public string State { get; set; } = "";
        public string? ImageUrl { get; set; }
        public bool Ready => State == "Completed" && !string.IsNullOrEmpty(ImageUrl);
    }

    /// <summary>Whether an experience can be played, as Roblox answers a signed-out visitor.</summary>
    public sealed record Playability(long UniverseId, string Status, bool IsPlayable);

    /// <summary>An experience's content maturity rating ("unrated" until its Maturity &amp; Compliance questionnaire is answered).</summary>
    public sealed record MaturityRating(string Maturity, string Label, int? MinimumAge)
    {
        public bool Rated => Maturity.Length > 0 && !string.Equals(Maturity, "unrated", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Roblox's answer about an API key: its name, the user who owns it, its scopes as "name: operations".</summary>
    public sealed record ApiKeyIntrospection(string Name, long OwnerUserId, List<string> Scopes, bool Enabled, bool Expired, DateTime? ExpiresUtc);

    // ── Open Cloud (key) ──

    public sealed class PublishResult
    {
        public long VersionNumber { get; set; }
    }

    public sealed class UniverseInfo
    {
        public long UniverseId { get; set; }
        public string DisplayName { get; set; } = "";
        public string Description { get; set; } = "";
        public string Visibility { get; set; } = "";
        public long? RootPlaceId { get; set; }
        public long? OwnerUserId { get; set; }
        public long? OwnerGroupId { get; set; }
    }

    public sealed class UniverseUpdate
    {
        /// <summary>PUBLIC or PRIVATE.</summary>
        public string? Visibility { get; set; }
        public bool? VoiceChatEnabled { get; set; }
        public bool? DesktopEnabled { get; set; }
        public bool? MobileEnabled { get; set; }
        public bool? TabletEnabled { get; set; }
        public bool? ConsoleEnabled { get; set; }
        public bool? VrEnabled { get; set; }
        public int? PrivateServerPriceRobux { get; set; }
        public bool DisablePrivateServers { get; set; }
    }

    public sealed class GamePassInfo
    {
        public long GamePassId { get; set; }
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public bool IsForSale { get; set; }
        public long? Price { get; set; }
        public long? IconAssetId { get; set; }
    }

    public sealed class DeveloperProductInfo
    {
        public long ProductId { get; set; }
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public bool IsForSale { get; set; }
        public long? Price { get; set; }
        public long? IconImageAssetId { get; set; }
    }

    /// <summary>A product to create or update: game pass or developer product share this shape.</summary>
    public sealed class ProductSpec
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public int PriceRobux { get; set; }
        public bool IsForSale { get; set; } = true;
        public byte[]? ImagePng { get; set; }
        /// <summary>Send only whether it is for sale (taking an old product off sale without re-sending its text).</summary>
        public bool OnlySaleState { get; set; }
    }

    public enum LuauTaskState { Unspecified, Queued, Processing, Cancelled, Complete, Failed }

    public sealed class LuauTaskResult
    {
        public string Path { get; set; } = "";
        public LuauTaskState State { get; set; }
        /// <summary>The script's return values, JSON-serialized by Roblox.</summary>
        public string? OutputJson { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public List<string> Logs { get; set; } = new();
        public bool Finished => State is LuauTaskState.Complete or LuauTaskState.Failed or LuauTaskState.Cancelled;
    }

    public sealed class MetricPoint
    {
        public DateTime Time { get; set; }
        public double Value { get; set; }
    }

    public sealed class MetricSeries
    {
        public string Metric { get; set; } = "";
        public Dictionary<string, string> Breakdown { get; set; } = new();
        public List<MetricPoint> Points { get; set; } = new();
    }

    public sealed class MetricQuery
    {
        public string Metric { get; set; } = "";
        /// <summary>OneMinute, HalfHour, OneHour, OneDay, OneWeek, OneMonth or None.</summary>
        public string Granularity { get; set; } = "OneDay";
        public DateTime StartUtc { get; set; }
        public DateTime EndUtc { get; set; }
        public List<string> Breakdown { get; set; } = new();
    }

    public sealed class UploadedAsset
    {
        public long AssetId { get; set; }
        public string OperationPath { get; set; } = "";
    }

    // ── The owner's session (the Creator Dashboard's own calls) ──

    /// <summary>Roblox's Maturity &amp; Compliance questionnaire, as the Creator Dashboard receives it.</summary>
    public sealed class Questionnaire
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public List<QuestionnaireSection> Sections { get; set; } = new();
    }

    public sealed class QuestionnaireSection
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public List<QuestionnaireQuestion> Questions { get; set; } = new();
    }

    public sealed class QuestionnaireQuestion
    {
        public const string Radio = "RadioButtonQuestion", CheckBox = "CheckBoxQuestion", TextBox = "TextBoxQuestion";

        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        /// <summary><see cref="Radio"/> (one option), <see cref="CheckBox"/> (one or more) or <see cref="TextBox"/>.</summary>
        public string Type { get; set; } = "";
        public string Help { get; set; } = "";
        public int? MaxInputLength { get; set; }
        public List<QuestionnaireOption> Options { get; set; } = new();
    }

    /// <summary>An answer choice; choosing it reveals its child questions and sections.</summary>
    public sealed class QuestionnaireOption
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public string Help { get; set; } = "";
        public List<QuestionnaireQuestion> ChildQuestions { get; set; } = new();
        public List<QuestionnaireSection> ChildSections { get; set; } = new();
    }

    /// <summary>
    /// One answer as the questionnaire service stores it: <see cref="Value"/> is JSON text — the chosen option's id
    /// as a JSON string for a radio question, an array of ids for check boxes, a string for a text box.
    /// </summary>
    public sealed record QuestionnaireAnswer(string QuestionId, string Value);

    /// <summary>Roblox's verdict on a set of answers: the age rating they produce, before or after submitting.</summary>
    public sealed class QuestionnairePreview
    {
        public string? AgeRating { get; set; }
        public int? MinimumAge { get; set; }
        public List<string> RestrictedCountries { get; set; } = new();
        public List<string> Descriptors { get; set; } = new();
        public string? Error { get; set; }
        public string? Warning { get; set; }
        public bool SubmitDisabled { get; set; }
    }

    /// <summary>Where one published set of answers stands with Roblox (the rating is given afterwards, by the age-rating body and sometimes a person).</summary>
    public sealed class QuestionnairePublishStatus
    {
        public const string Pending = "pending", Assigned = "assigned";

        public long Id { get; set; }
        /// <summary>pending, assigned (rated), or failed / error / rejected; lower case.</summary>
        public string State { get; set; } = "";
        public string? Error { get; set; }
        /// <summary>When Roblox last changed it: a refused publication sent again may keep its id.</summary>
        public DateTime? UpdatedUtc { get; set; }
        public bool Refused => State is "failed" or "error" or "rejected";
    }

    public sealed class QuestionnaireCheck
    {
        public bool Valid { get; set; }
        public string? SubmissionId { get; set; }
        /// <summary>Question id → why Roblox refused its answer.</summary>
        public List<(string QuestionId, string Reason)> Failures { get; set; } = new();
    }
}
