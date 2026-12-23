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
