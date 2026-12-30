module GameTime.Data.Migrations.Migrate23

open System.Data
open System.Linq

open Dapper
open Dapper.FSharp.SQLite

open GameTime.Data.Entities

/// Rebuilds Play grouped by game, in one tree instead of a table and two indexes, which halves its size.
///
/// - Id was "int identity primary key", which SQLite doesn't treat as the rowid (see Migrate15), so it had an index of
///   its own, and so did GameId.
/// - Plays are read a game at a time, and this keeps each game's together. Making Id the rowid, as Migrate15 did for
///   Game, would scatter them: reading a popular game took over 50 times as many pages.
/// - A play is only unique within its game now, so one that's moved to another game on BGG stays in the old one too.
/// - It needs room for the new table twice, in the database and in the write-ahead log, besides what Litestream keeps.
///   The old table's space is reused, but the file doesn't shrink without a vacuum.
let Run (conn: IDbConnection) =
    task {
        let! results =
            select {
                for m in table<Migration> do
                where (m.Id = 23L)
            }
            |> conn.SelectAsync<Migration>

        if results.Count() = 0 then
            // Otherwise every row's game would be looked up. The pragma is a no-op inside a transaction, so it's set
            // before one starts; MigrationRunner turns it back on afterward.
            let! _ = "PRAGMA foreign_keys = OFF;" |> conn.ExecuteAsync

            use transaction = conn.BeginTransaction()

            let! _ =
                """
                    create table Play_new
                    (
                        GameId int not null references Game (Id),
                        Id int not null,
                        Length int not null,
                        PlayerCount int not null,
                        UserId int null,
                        PlayedGregorianDay int null,
                        primary key (GameId, Id)
                    ) without rowid;
                """
                |> conn.ExecuteAsync

            // In the new table's order, so that its pages are filled one after another. The default timeout is for
            // waiting on locks, but it applies to the whole command.
            let! _ =
                conn.ExecuteAsync(
                    """
                        insert into Play_new (GameId, Id, Length, PlayerCount, UserId, PlayedGregorianDay)
                        select GameId, Id, Length, PlayerCount, UserId, PlayedGregorianDay
                        from Play
                        order by GameId, Id;
                    """,
                    commandTimeout = 0)

            let! _ = conn.ExecuteAsync("drop table Play;", commandTimeout = 0)
            let! _ = "alter table Play_new rename to Play;" |> conn.ExecuteAsync

            let! _ =
                insert {
                    into table<Migration>
                    value { Id = 23L }
                } |> conn.InsertAsync

            transaction.Commit()

        return ()
    }
