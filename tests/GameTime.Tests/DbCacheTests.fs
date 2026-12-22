module GameTime.Tests.DbCacheTests

open System
open System.Collections.Generic
open System.Reflection
open PolyType.Abstractions
open PolyType.ReflectionProvider
open Xunit

open GameTime.Data
open GameTime.Services.Internal

/// The 'T of every CacheEntry<'K, 'T> that GameTime defines as a static member or module value
let cachedTypes =
    typeof<CachedCollection>.Assembly.GetTypes()
    |> Seq.filter (fun t -> not t.ContainsGenericParameters)
    |> Seq.collect _.GetProperties(BindingFlags.Static ||| BindingFlags.Public ||| BindingFlags.NonPublic)
    |> Seq.map _.PropertyType
    |> Seq.filter (fun t -> t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<DbCache.CacheEntry<_, _>>)
    |> Seq.map (fun t -> t.GetGenericArguments()[1])
    |> Seq.distinct
    |> Seq.toList

/// GameTime's own types within a type that PolyType would build through a constructor with parameters
let typesNeedingConstructorArguments (root: Type) =
    let seen = HashSet<Type>()
    let found = List<Type>()

    let rec visit (t: Type) =
        if seen.Add t then
            match ReflectionTypeShapeProvider.Default.GetTypeShape t with
            | :? IObjectTypeShape as shape ->
                if t.Assembly = typeof<CachedCollection>.Assembly
                   && not (isNull shape.Constructor)
                   && shape.Constructor.Parameters.Count > 0 then
                    found.Add t

                for property in shape.Properties do
                    visit property.PropertyType.Type
            | :? IEnumerableTypeShape as shape -> visit shape.ElementType.Type
            | :? IDictionaryTypeShape as shape ->
                visit shape.KeyType.Type
                visit shape.ValueType.Type
            | :? IOptionalTypeShape as shape -> visit shape.ElementType.Type
            | _ -> ()

    visit root
    List.ofSeq found

/// Caching a BGG collection used to throw in production only. PolyType fills in constructor arguments through
/// reflection on fields that the published build's trimming removes, so cached records have to be CLIMutable, which
/// has it use the parameterless constructor instead.
[<Fact>]
let ``cached types don't need constructor arguments, which break in trimmed builds`` () =
    // Guards against the search above quietly finding nothing
    Assert.Contains(typeof<CachedCollection>, cachedTypes)

    let broken = cachedTypes |> List.collect typesNeedingConstructorArguments |> List.distinct |> List.map _.FullName
    Assert.True(broken.IsEmpty, $"""Add [<CLIMutable>] to: {String.Join(", ", broken)}""")
