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
    static member CURRENT_VERSION = 4
    /// The idle job gives up on a game after this many failed fetches in a row. Opening its page still fetches it.
    static member MAX_FETCH_ATTEMPTS = 5
    /// Games on this version only need their BGG info and votes refetched to reach CURRENT_VERSION, not their plays
    static member INFO_ONLY_UPGRADE_FROM = 3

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

[<CLIMutable>]
[<DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)>]
type Migration =
    { Id: int64 }

type CacheItem =
    { Id: string
      Version: int
      Data: byte array }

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
 
