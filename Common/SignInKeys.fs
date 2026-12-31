/// Keeps the keys that sign login and antiforgery cookies in a folder of our choosing, when KeysPath is set
module GameTime.Common.SignInKeys

open System
open System.IO
open Microsoft.AspNetCore.DataProtection
open Microsoft.Extensions.DependencyInjection

/// <summary>
/// keeps the keys in this folder. ASP.NET otherwise keeps them in the home directory, which a deployment in a container
/// replaces, signing everyone out.
/// </summary>
let configure (services: IServiceCollection) (path: string) =
    // Created now, so that a bad path stops the server from starting instead of failing the first login. Anyone who can
    // read the keys can sign in as anyone, so only this user can.
    if OperatingSystem.IsWindows() then
        Directory.CreateDirectory path |> ignore
    else
        let ownerOnly = UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
        Directory.CreateDirectory(path, ownerOnly) |> ignore

    services.AddDataProtection().PersistKeysToFileSystem(DirectoryInfo path) |> ignore
