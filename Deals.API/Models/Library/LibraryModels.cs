namespace Deals.API.Models.Library;

using Deals.API.Models.Reviews;
using Deals.BusinessLogic.Models.Library;

/// <summary>
/// One entry of a Playnite library export. Properties keep the exact JSON names the exporter emits;
/// extra fields are ignored by design so exports from newer Playnite builds keep working.
/// <see cref="Added"/> stays a string because Playnite serializes .NET dates as
/// <c>/Date(&lt;epoch-milliseconds&gt;)/</c>, which System.Text.Json cannot bind to <see cref="DateTime"/>.
/// </summary>
public sealed class PlayniteLibraryEntry
{
    public string? GameId { get; set; }
    public string? PluginId { get; set; }
    public string? Source { get; set; }
    public string? Name { get; set; }
    public bool? IsInstalled { get; set; }
    public string? Added { get; set; }
}

/// <summary>
/// Result of a Playnite import. <see cref="Unresolved"/> is always 0 in this phase (the canonical
/// catalog does not exist yet); <see cref="ByStore"/> counts accepted entries per canonical store.
///
/// <para>
/// The last four fields are the completion summary both imports share
/// (<c>odd/tasks/library-import-summary.md</c>, S2/S3) and are optional so a consumer written against the
/// five-field shape keeps compiling: <see cref="Updated"/> keeps counting every matched row, and
/// <see cref="Modified"/> is the subset where a business column actually changed before the write
/// (<c>title</c>, <c>is_installed</c>, the merged <c>added_at</c> and <c>game_id</c>; never
/// <c>imported_at</c>). <see cref="Deleted"/> is a constant 0 and <see cref="DeletedItems"/> always empty:
/// neither import prunes. <see cref="AddedItems"/> names the inserted rows as <c>{title, platform}</c>
/// (platform is the canonical store key) up to <c>LibraryImportSummary.MaxListedItems</c> rows inclusive,
/// and is empty beyond that bound rather than a truncated preview. Both endpoints fill these fields with
/// <see cref="From"/>, so a null or empty <see cref="AddedItems"/> only ever means "not reported by an
/// older shape" or "more than the bound", never "nothing was added".
/// </para>
/// </summary>
public sealed record LibraryImportResponse(
    int Imported,
    int Updated,
    int Unresolved,
    int UnsupportedSource,
    IReadOnlyDictionary<string, int> ByStore,
    int Modified = 0,
    int Deleted = 0,
    IReadOnlyList<LibraryImportItemResponse>? AddedItems = null,
    IReadOnlyList<LibraryImportItemResponse>? DeletedItems = null)
{
    /// <summary>
    /// The one mapping both import endpoints use, so the Playnite upload and the Heroic upload cannot report
    /// different summaries for the same loop.
    /// </summary>
    public static LibraryImportResponse From(
        LibraryImportSummary summary,
        int unsupportedSource,
        IReadOnlyDictionary<string, int> byStore) => new(
        summary.Imported,
        summary.Updated,
        0,
        unsupportedSource,
        byStore,
        summary.Modified,
        summary.Deleted,
        summary.AddedItems.Select(LibraryImportItemResponse.From).ToList(),
        summary.DeletedItems.Select(LibraryImportItemResponse.From).ToList());
}

/// <summary>
/// One row of the import summary's item lists: the title as imported and the platform it was accepted
/// under, which is the canonical store key (<c>steam</c>, <c>epic</c>, ...), not an OS.
/// </summary>
public sealed record LibraryImportItemResponse(string Title, string Platform)
{
    public static LibraryImportItemResponse From(LibraryImportItem item) => new(item.Title, item.Platform);
}

/// <summary>
/// One accepted library row. PluginId is never exposed. The trailing fields are the read-only price
/// binding: <c>PriceState</c> is <c>exact | title_candidate | none | subscription</c>, and the amounts
/// are MXN minor units (null when there is no converted price). No field implies ownership.
/// <see cref="Title"/> is the canonical <c>games.title</c> when the row has a canonical link, and the
/// imported <c>user_library.title</c> only when it does not: an admin edit of the canonical name shows up
/// here and a Playnite reimport cannot overwrite it.
/// <see cref="GameId"/> is the canonical link (null when the row has no identity) and <see cref="Review"/>
/// is the caller's most recently written review for this exact <c>(gameId, platform)</c>, or null when
/// there is none. A pair can hold several reviews (a replay is a new review): the row is a compact badge,
/// so it carries the newest and the drawer fetches the full list from <c>/api/reviews</c>.
/// <see cref="IsFavorite"/> is the user's mark on the canonical game (false for a row without identity) and
/// <see cref="PlayedYears"/> are every year the pair was played, newest first, derived from <em>all</em> its
/// reviews: the year filter and the per-year report read this, not only the newest review.
/// </summary>
public sealed record LibraryItemResponse(
    long UserLibraryId,
    string Store,
    string StoreGameId,
    string Title,
    string State,
    bool? IsInstalled,
    DateTime? AddedAt,
    DateTime ImportedAt,
    string PriceState,
    string? BindingSource,
    int? SteamAppId,
    int? BestOfficialMinor,
    int? BestKeyshopMinor,
    int? HistoryLowMinor,
    int? BasePriceMinor,
    string? BaseCurrency,
    long? GameId,
    ReviewResponse? Review,
    string? ImageUrl,
    bool IsFavorite,
    IReadOnlyList<int> PlayedYears);

/// <summary>
/// Body of a cover sync pass. <see cref="Limit"/> is optional: the service applies its own default and
/// rejects a value outside 1..<c>LibraryCoverService.MaxLimit</c>.
/// </summary>
public sealed record LibraryCoverSyncRequest(int? Limit);

/// <summary>
/// Body of a store price sync pass. <see cref="Limit"/> is optional: the service applies its own default
/// and rejects a value outside 1..<c>LibraryStorePriceLimits.Max</c>.
/// </summary>
public sealed record LibraryStorePriceSyncRequest(int? Limit);

/// <summary>
/// Wire contract of a store price pass. <see cref="Pending"/> is what the pass still has to visit when the
/// response leaves, so the caller loops on it instead of guessing a batch size.
/// </summary>
public sealed record LibraryStorePriceSyncResponse(
    int Pending,
    int Unsupported,
    int Updated,
    int Failed,
    int Rejected,
    int Remaining)
{
    public static LibraryStorePriceSyncResponse From(LibraryStorePriceSyncResult result) => new(
        result.Pending,
        result.Unsupported,
        result.Updated,
        result.Failed,
        result.Rejected,
        result.Remaining);
}

/// <summary>
/// Body of a manual addition (docs/PLAN_CONSOLE.md §5). <see cref="GameId"/> attaches the row to an
/// existing canonical game; <see cref="Create"/> forces a new canonical row when the typed title matches
/// existing games. With neither, matching titles are answered with <c>candidates</c> and nothing is
/// written: identity is never asserted by title. The client never sends a cover URL (same rule as
/// <c>covers/sync</c>): art is written later by a server pass.
/// </summary>
public sealed record ManualLibraryAddRequest(
    string? Store,
    string? Title,
    long? GameId,
    bool Create,
    bool? IsInstalled,
    DateTime? AddedAt,
    long? IgdbId);

/// <summary>Existing catalog row matching the typed title, for the manual-add dialog.</summary>
public sealed record GameCandidateResponse(long GameId, string Title, int? ReleaseYear, string? ImageUrl, bool InLibrary)
{
    public static GameCandidateResponse From(ManualGameCandidate candidate) =>
        new(candidate.GameId, candidate.Title, candidate.ReleaseYear, candidate.ImageUrl, candidate.InLibrary);
}

/// <summary>
/// Result of a manual addition. <see cref="Outcome"/> is one of <c>created | attached | duplicate |
/// candidates</c>; on <c>candidates</c> nothing was written and the list holds the choices.
/// </summary>
public sealed record ManualLibraryAddResponse(
    string Outcome,
    int Created,
    int Attached,
    int DuplicateRow,
    long GameId,
    long UserLibraryId,
    IReadOnlyList<GameCandidateResponse> Candidates)
{
    public static ManualLibraryAddResponse From(ManualLibraryAddResult result) => new(
        result.Outcome,
        result.Created,
        result.Attached,
        result.DuplicateRow,
        result.GameId,
        result.UserLibraryId,
        result.Candidates.Select(GameCandidateResponse.From).ToList());
}

/// <summary>One provider row from the manual-add title search (display only).</summary>
public sealed record ManualSearchHitResponse(
    long IgdbId,
    string Title,
    int? ReleaseYear,
    string? ImageUrl,
    IReadOnlyList<ManualSearchPlatformResponse> Platforms);

/// <summary>Console a search hit belongs to, as the provider reports it.</summary>
public sealed record ManualSearchPlatformResponse(int Id, string Name);

/// <summary>
/// Result of the manual-add title search. <see cref="Source"/> is <c>"igdb"</c> when the provider
/// answered and null when it is unconfigured or failed: the dialog must read that as "unavailable",
/// not as "no results". Read-only, never writes.
/// </summary>
public sealed record ManualSearchResponse(string? Source, IReadOnlyList<ManualSearchHitResponse> Hits, int Page, int PageSize, bool HasMore)
{
    public static ManualSearchResponse From(ManualSearchResult result) => new(
        result.Source,
        result.Hits
            .Select(hit => new ManualSearchHitResponse(
                hit.SourceId,
                hit.Title,
                hit.ReleaseYear,
                hit.ImageUrl,
                hit.Platforms
                    .Select(platform => new ManualSearchPlatformResponse(platform.Id, platform.Name))
                    .ToList()))
            .ToList(),
        result.Page,
        result.PageSize,
        result.HasMore);
}

/// <summary>
/// Wire contract of a cover sync pass, mirroring <c>Deals.Web/lib/contracts/library-covers.ts</c>.
/// <see cref="Updated"/> is split by the source that resolved each game, and <see cref="Unmatched"/> (no
/// provider had art) stays apart from <see cref="Failed"/> (a source could not be consulted at all).
/// </summary>
public sealed record LibraryCoverSyncResponse(
    int Missing,
    int Updated,
    int UpdatedBySteam,
    int UpdatedByIgdb,
    int UpdatedBySteamGridDb,
    int Unmatched,
    int Failed,
    int Remaining)
{
    public static LibraryCoverSyncResponse From(LibraryCoverSyncResult result) => new(
        result.Missing,
        result.Updated,
        result.UpdatedBySteam,
        result.UpdatedByIgdb,
        result.UpdatedBySteamGridDb,
        result.Unmatched,
        result.Failed,
        result.Remaining);
}

/// <summary>One SteamGridDB autocomplete candidate for the manual cover picker (display only).</summary>
public sealed record SteamGridDbCoverCandidateResponse(int Id, string Name, bool Verified);

/// <summary>
/// Result of the manual cover picker's SteamGridDB title search. <see cref="Source"/> is <c>"steamgriddb"</c>
/// when the provider answered and null when it is unconfigured or failed: the picker must read that as
/// "unavailable", not as "no hits". The autocomplete payload carries no artwork, so a candidate is only an id
/// and a name — the URL is resolved by <c>PUT /api/games/{gameId}/cover</c> once a row is picked. Read-only,
/// never writes.
/// </summary>
public sealed record SteamGridDbCoverSearchResponse(
    string? Source,
    IReadOnlyList<SteamGridDbCoverCandidateResponse> Candidates)
{
    public static SteamGridDbCoverSearchResponse From(SteamGridDbSearchResult result) => new(
        result.Source,
        result.Candidates
            .Select(candidate => new SteamGridDbCoverCandidateResponse(candidate.Id, candidate.Name, candidate.Verified))
            .ToList());
}
