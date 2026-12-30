module GameTime.Tests.MigrationTests

open Dapper
open Microsoft.Data.Sqlite
open Xunit

open GameTime.Data.Migrations

[<Fact>]
let ``migration 20 deletes only the removed dashboard report's cached lists`` () =
    task {
        use conn = new SqliteConnection("Data Source=:memory:")
        conn.Open()

        let! _ =
            conn.ExecuteAsync
                """
                    create table Migration (Id integer primary key);
                    create table CacheItem (Id text primary key not null, Version int not null, Data blob not null);
                    insert into CacheItem values
                        ('dashboard-report:recent-most-played:players:1', 1, x'00'),
                        ('dashboard-report:recent-most-played:players:8', 2, x'00'),
                        ('dashboard-report:recent-games', 2, x'00'),
                        ('dashboard-report:popular-now:players:1', 2, x'00'),
                        ('game-stats-13', 2, x'00');
                """

        // The second run has to do nothing
        do! Migrate20.Run conn
        do! Migrate20.Run conn

        let! ids = conn.QueryAsync<string> "select Id from CacheItem order by Id"

        Assert.Equal<string list>(
            [ "dashboard-report:popular-now:players:1"; "dashboard-report:recent-games"; "game-stats-13" ],
            List.ofSeq ids)
    }

[<Fact>]
let ``migration 21 leaves only expansions to refetch`` () =
    task {
        use conn = new SqliteConnection("Data Source=:memory:")
        conn.Open()

        let! _ =
            conn.ExecuteAsync
                """
                    create table Migration (Id integer primary key);
                    create table Game (Id integer primary key, ItemType text null, UpdateVersion int null);
                    insert into Game values
                        (1, 'boardgame', 4), (2, 'boardgameexpansion', 4), (3, null, 4), (4, 'boardgame', 2),
                        (5, 'boardgame', null);
                """

        // The second run has to do nothing
        do! Migrate21.Run conn
        do! Migrate21.Run conn

        let! versions = conn.QueryAsync<string> "select Id || ':' || coalesce(UpdateVersion, '-') from Game order by Id"
        Assert.Equal<string list>([ "1:5"; "2:4"; "3:5"; "4:2"; "5:-" ], List.ofSeq versions)
    }

[<Fact>]
let ``migration 22 refetches every game that BGG has`` () =
    task {
        use conn = new SqliteConnection("Data Source=:memory:")
        conn.Open()

        let! _ =
            conn.ExecuteAsync
                """
                    create table Migration (Id integer primary key);
                    create table Game (Id integer primary key, ItemType text null, UpdateVersion int null);
                    insert into Game values
                        (1, 'boardgame', 5), (2, 'boardgameexpansion', 4), (3, null, 5), (4, null, 2);
                """

        // The second run has to do nothing
        do! Migrate22.Run conn
        do! Migrate22.Run conn

        let! versions = conn.QueryAsync<string> "select Id || ':' || UpdateVersion from Game order by Id"
        Assert.Equal<string list>([ "1:5"; "2:4"; "3:6"; "4:2" ], List.ofSeq versions)
        let! dictionaries = conn.QueryAsync<int64> "select Id from XmlDictionary"
        Assert.Equal<int64 list>([ 1L ], List.ofSeq dictionaries)
    }
