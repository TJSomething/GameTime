module GameTime.Data.Migrations.Migrate15

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

/// Rebuilds Game so Id is the rowid. SQLite only aliases the rowid for a column declared exactly INTEGER PRIMARY KEY,
/// so "int identity primary key" got a separate unique index, and every Game lookup by Id searched that index and then
/// the table. Now it's a single search.
///
/// SQLite can't change a column's type in place, so this copies the rows into a new table and swaps it in. Callers
/// always insert an explicit Id (the BGG id), so the rowid's auto-assignment on a null Id never comes into play.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 15L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            // Dropping Game with foreign keys on would check every Play row that references it. The pragma is a no-op
            // inside a transaction, so it's set before one starts; MigrationRunner turns it back on afterward.
            let! _ = "PRAGMA foreign_keys = OFF;" |> conn.ExecuteAsync

            use transaction = conn.BeginTransaction()

            let! _ =
                """
                    create table Game_new
                    (
                        Id integer primary key,
                        Title text null,
                        AddedAt text not null,
                        UpdateStartedAt text null,
                        UpdateTouchedAt text null,
                        UpdateFinishedAt text null,
                        FetchedPlays int not null,
                        TotalPlays int not null,
                        YearPublished int null,
                        BoxMinPlayTime int null,
                        BoxPlayTime int null,
                        BoxMaxPlayTime int null,
                        BoxMinPlayers int null,
                        BoxMaxPlayers int null,
                        UpdateVersion int null,
                        UsersRated int null,
                        AverageRating double null,
                        BayesAverageRating double null,
                        StdDevRating double null,
                        Owned int null,
                        NumWeights int null,
                        AverageWeight double null
                    );
                """
                |> conn.ExecuteAsync

            // Columns are named rather than relying on SELECT * so a difference in column order can't shift values
            let! _ =
                """
                    insert into Game_new (
                        Id, Title, AddedAt, UpdateStartedAt, UpdateTouchedAt, UpdateFinishedAt, FetchedPlays,
                        TotalPlays, YearPublished, BoxMinPlayTime, BoxPlayTime, BoxMaxPlayTime, BoxMinPlayers,
                        BoxMaxPlayers, UpdateVersion, UsersRated, AverageRating, BayesAverageRating, StdDevRating,
                        Owned, NumWeights, AverageWeight)
                    select
                        Id, Title, AddedAt, UpdateStartedAt, UpdateTouchedAt, UpdateFinishedAt, FetchedPlays,
                        TotalPlays, YearPublished, BoxMinPlayTime, BoxPlayTime, BoxMaxPlayTime, BoxMinPlayers,
                        BoxMaxPlayers, UpdateVersion, UsersRated, AverageRating, BayesAverageRating, StdDevRating,
                        Owned, NumWeights, AverageWeight
                    from Game;
                """
                |> conn.ExecuteAsync

            let! _ = "drop table Game;" |> conn.ExecuteAsync
            let! _ = "alter table Game_new rename to Game;" |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 15L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
