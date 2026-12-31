module GameTime.Tests.SignInKeysTests

open System.IO
open System.Security.Cryptography
open Microsoft.AspNetCore.DataProtection
open Microsoft.Extensions.DependencyInjection
open Xunit

open GameTime.Common

/// Does something as a server that has just started with its keys in this folder
let private withServer (path: string) (action: IDataProtector -> 'T) =
    let services = ServiceCollection()
    SignInKeys.configure services path
    use provider = services.BuildServiceProvider()
    action (provider.GetRequiredService<IDataProtectionProvider>().CreateProtector "cookies")

[<Fact>]
let ``cookies still work after a restart with the same keys folder, but not with another`` () =
    let root = Directory.CreateTempSubdirectory "gametime-tests-"

    try
        let path = Path.Combine(root.FullName, "new", "keys")
        let cookie = withServer path _.Protect("signed in")

        Assert.Equal("signed in", withServer path _.Unprotect(cookie))
        Assert.Single(Directory.GetFiles path) |> ignore

        let other = Path.Combine(root.FullName, "other")
        Assert.Throws<CryptographicException>(fun () -> withServer other _.Unprotect(cookie) |> ignore) |> ignore
    finally
        root.Delete true
