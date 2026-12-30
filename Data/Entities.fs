module GameTime.Data.Entities

open System
open System.Diagnostics.CodeAnalysis
open System.Reflection

[<CLIMutable>]
type Game =
    { Id: int
      Title: string option
      YearPublished: int option
      BoxMinPlayTime: int option
      BoxPlayTime: int option
      BoxMaxPlayTime: int option
      BoxMinPlayers: int option
      BoxMaxPlayers: int option
      UsersRated: int option
      AverageRating: double option
      BayesAverageRating: double option
      StdDevRating: double option
      Owned: int option
      NumWeights: int option
      AverageWeight: double option
      AddedAt: DateTime
      UpdateStartedAt: DateTime option
      UpdateTouchedAt: DateTime
      UpdateFinishedAt: DateTime option
      UpdateVersion: int option
      FetchedPlays: int
      TotalPlays: int
      /// BGG's item type ("boardgame" or "boardgameexpansion"), or None when BGG returned no such item: a video game,
      /// a deleted entry, or a game not fetched since this was added
      ItemType: string option
      /// Fetches started since the last one that finished; the idle job stops retrying at MAX_FETCH_ATTEMPTS
      FetchAttempts: int }
    with
    static member CURRENT_VERSION = 6
    /// The idle job gives up on a game after this many failed fetches in a row. Opening its page still fetches it.
    static member MAX_FETCH_ATTEMPTS = 5
    /// Games on this version or later only need their BGG info and votes refetched to reach CURRENT_VERSION, not their plays
    /// Raise this to the new CURRENT_VERSION when a version changes how plays are fetched or stored, or older games will
    /// skip the play refetch they need.
    static member INFO_ONLY_UPGRADE_FROM = 3
    /// BGG's "Unpublished Prototype", a catch-all entry for logging plays of unreleased designs. It isn't a game, but
    /// it has enough plays to fill lists, so the finder and the dashboard leave it out.
    static member UNPUBLISHED_PROTOTYPE_ID = 18291

type PlayerCountVote =
    { GameId: int
      PlayerCount: int option
      Best: int
      Recommended: int
      NotRecommended: int }

[<CLIMutable>]
type Play =
    { Id: int
      GameId: int
      UserId: int option
      Length: int
      PlayerCount: int
      PlayedGregorianDay: int option }

type PlayAmountStats =
    { GameId: int
      Month: int option
      PlayerCount: int option
      UniquePlayers: int
      MinutesPlayed: int
      PlayCount: int }

/// How many users came back to a game at one player count months after their first play there. Only plays logged
/// with a length are stored, so a user's history here is their length-logged plays.
type PlayerReturnStats =
    { GameId: int
      PlayerCount: int
      /// Users whose first play at this count was at least ELIGIBLE_DAYS before the fetch
      EligibleUsers: int
      /// Of those, users who played at this count again at least RETURN_AFTER_DAYS after their first play
      ReturnedUsers: int }
    with
    // Migrate18's backfill passes these into its SQL, so it measures the same way a fetch does
    static member ELIGIBLE_DAYS = 365
    static member RETURN_AFTER_DAYS = 180
    /// Play days (DateOnly.DayNumber) before this are typos or bogus dates; BGG users can enter anything. The 1970s are
    /// the first decade where most logged plays are dated after their game was published (96%; half or less before).
    static member FIRST_VALID_DAY = DateOnly(1970, 1, 1).DayNumber

[<CLIMutable>]
[<DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)>]
type Migration =
    { Id: int64 }

type CacheItem =
    { Id: string
      Version: int
      Data: byte array
      /// unix seconds, UTC; None never expires
      ExpiresAt: int64 option }

type Report =
    { Id: Guid
      CreatedAt: DateTime
      UpdatedAt: DateTime
      Status: string
      Query: string
      Result: string option }

type PlayTimePercentile =
    { GameId: int
      PlayerCount: int option
      Percentile: int
      PlayTime: int }

/// Reference record fields to ensure that entities property names can be reflected for queries
let inline PreserveRecordFields<'T> =
    FSharp.Reflection.FSharpType.GetRecordFields(typeof<'T>, BindingFlags.Public ||| BindingFlags.Instance ||| BindingFlags.NonPublic)
    |> ignore
 
