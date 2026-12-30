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

[<Fact>]
let ``migration 23 keeps every play and its game`` () =
    task {
        use conn = new SqliteConnection("Data Source=:memory:")
        conn.Open()

        let! _ =
            conn.ExecuteAsync
                """
                    create table Migration (Id integer primary key);
                    create table Game (Id integer primary key);
                    create table Play
                    (
                        Id int identity constraint Play_pk primary key,
                        GameId int not null,
                        Length int not null,
                        PlayerCount int not null, UserId int null, PlayedGregorianDay int null,
                        foreign key(GameId) References Game(Id)
                    );
                    create index play_by_game_id on Play (GameId);
                    insert into Game values (13), (822);
                    insert into Play (Id, GameId, Length, PlayerCount, UserId, PlayedGregorianDay) values
                        (3, 822, 45, 2, 7, 737000), (2, 13, 60, 4, null, null), (1, 822, 30, 5, 8, null);
                """

        // The second run has to do nothing
        do! Migrate23.Run conn
        do! Migrate23.Run conn

        let! plays =
            conn.QueryAsync<string>
                "select concat_ws(',', GameId, Id, Length, PlayerCount, coalesce(UserId, '-'), coalesce(PlayedGregorianDay, '-'))
                 from Play order by GameId, Id"

        Assert.Equal<string list>([ "13,2,60,4,-,-"; "822,1,30,5,8,-"; "822,3,45,2,7,737000" ], List.ofSeq plays)

        // One tree, with no indexes beside it
        let! names = conn.QueryAsync<string> "select name from sqlite_master where tbl_name like 'Play%'"
        Assert.Equal<string list>([ "Play" ], List.ofSeq names |> List.filter (fun n -> not (n.StartsWith "sqlite_autoindex")))
        let! trees = conn.ExecuteScalarAsync<int64> "select count(distinct rootpage) from sqlite_master where tbl_name = 'Play'"
        Assert.Equal(1L, trees)
    }
