module GameTime.Tests.ScratchDatabase

open System
open System.IO
open Xunit

open GameTime.Data

/// The xUnit collection for modules that use the scratch database: it runs their tests one at a time, since some
/// of them lock it
[<Literal>]
let COLLECTION = "scratch database"

/// DbContext reads its settings once per process, so every test that uses it shares this one migrated database
let connectionString =
    lazy
        (let path = Path.Combine(Directory.CreateTempSubdirectory("gametime-tests-").FullName, "test.db")
         let connectionString = $"Data Source={path}"
         Environment.SetEnvironmentVariable("GAMETIME_sqliteConnectionString", connectionString)
         use db = new DbContext()
         Assert.Equal(path, db.GetConnection().DataSource)
         MigrationRunner.safeInit (db.GetConnection())
         connectionString)
