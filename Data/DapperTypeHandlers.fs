module GameTime.Data.DapperTypeHandlers

open System
open System.Data

open Dapper
open Dapper.FSharp.SQLite

/// Dapper.FSharp's OptionTypes has no handler for double option, so Dapper rejects one as a query parameter.
/// (Reading one works without a handler, and keeps working with this one.)
type OptionDoubleHandler() =
    inherit SqlMapper.TypeHandler<double option>()

    override _.SetValue(param: IDbDataParameter, value: double option) =
        param.Value <-
            match value with
            | Some v -> box v
            | None -> box DBNull.Value

    override _.Parse(value: obj) =
        match value with
        | null
        | :? DBNull -> None
        // SQLite hands back an integer for a whole number stored without REAL affinity
        | v -> Some(Convert.ToDouble v)

/// Registers Dapper.FSharp's option handlers and the ones it lacks. Call once, before any query.
let register () =
    OptionTypes.register ()
    SqlMapper.AddTypeHandler(OptionDoubleHandler())
