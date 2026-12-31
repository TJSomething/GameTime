namespace GameTime

#nowarn "20"

open System
open System.Threading.Tasks
open GameTime.Common
open GameTime.Data
open GameTime.Fetching
open GameTime.Finder
open GameTime.Speed
open GameTime.Games
open GameTime.LookUp
open GameTime.Reporting
open GameTime.Accounts
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Identity
open Microsoft.AspNetCore.Mvc
open Microsoft.AspNetCore.Routing
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Primitives

open Prometheus

module Program =
    let exitCode = 0
    
    type AsDelegate<'Controller, 'Result> =
        delegate of [<FromServices>] controller: 'Controller * context: HttpContext -> 'Result
    
    type AsDelegate2<'Controller, 'Arg1, 'Result> =
        delegate of [<FromServices>] controller: 'Controller * context: HttpContext * arg1: 'Arg1 -> 'Result

    [<EntryPoint>]
    let main args =
        let builder = WebApplication.CreateSlimBuilder(args)
        
        let configurationRoot =
            ConfigurationBuilder()
                .AddJsonFile("settings.json", optional = true)
                .AddEnvironmentVariables("GAMETIME_")
                .Build()
                
        let sentryDsn =
            configurationRoot["SentryDsn"]
            |> Option.ofObj
            |> Option.filter (String.IsNullOrWhiteSpace >> not)

        sentryDsn |> Option.iter (ErrorReporting.configure builder.WebHost)

        configurationRoot["KeysPath"]
        |> Option.ofObj
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> Option.iter (SignInKeys.configure builder.Services)

        // Shared with DbContext, since reading from a Litestream replica turns on read-only mode too
        let dbSettings = DbSettings.current ()
        let ReadOnly = dbSettings.ReadOnly
                
        let PathBase =
            Option.ofObj(configurationRoot.GetValue<string>("PathBase"))
            |> Option.defaultValue ""
        
        // Checked here rather than when it's first used, so that a bad value stops the server from starting
        let BggRequestDelay = configurationRoot.GetValue<int>("BggRequestDelay", 2000)
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(BggRequestDelay, "BggRequestDelay")

        builder.Services.AddMetricServer(fun options ->
            options.Port <- configurationRoot.GetValue<uint16>("PrometheusMetricPort", 9090us))

        builder.Services.AddSingleton<AppConfig>(fun _ ->
            let BggFrontendToken = configurationRoot.GetValue<string>("BggFrontendToken")
            let BggBackendToken = configurationRoot.GetValue<string>("BggBackendToken")
            ArgumentNullException.ThrowIfNullOrWhiteSpace(BggFrontendToken, "BggFrontendToken")
            // Read-only mode never calls BGG from here
            if not ReadOnly then
                ArgumentNullException.ThrowIfNullOrWhiteSpace(BggBackendToken, "BggBackendToken")
            {
                PathBase = PathBase
                BggFrontendToken = BggFrontendToken
                BggBackendToken = BggBackendToken
                BggRequestDelay = BggRequestDelay
                ReadOnly = ReadOnly
            })
        
        builder.Services.AddScoped<DbContext>()
        
        builder.Services.AddTransient<IEmailSender<AppUser>, FakeEmailSender>()
        
        builder.Services.AddIdentity<AppUser, string>(fun options ->
            options.SignIn.RequireConfirmedEmail <- true
            options.Password.RequireDigit <- false
            options.Password.RequireLowercase <- false
            options.Password.RequireNonAlphanumeric <- false
            options.Password.RequireUppercase <- false
            options.Password.RequiredLength <- 12)
            .AddDefaultTokenProviders()
        
        builder.Services.ConfigureApplicationCookie(fun options ->
            options.LoginPath <- $"{PathBase}/login"
            options.LogoutPath <- $"{PathBase}/logout")
            
        builder.Services.AddTransient<IUserStore<AppUser>, AppUserStore>()
        builder.Services.AddTransient<IRoleStore<string>, AppRoleStore>()
        
        builder.Services.AddDistributedMemoryCache()
        
        builder.Services.AddAuthorization()

        builder.Services.AddSession(fun options ->
            options.IdleTimeout <- TimeSpan.FromSeconds(3600L)
            options.Cookie.HttpOnly <- true
            options.Cookie.IsEssential <- true)
        
        builder.Services.AddAntiforgery(fun options -> options.HeaderName <- "X-XSRF-TOKEN")
        
        builder.Services.AddMemoryCache(fun opt ->
            opt.SizeLimit <-
                (configurationRoot["CacheSizeBytes"]
                    |> Option.ofObj
                    |> Option.map int64
                    |> Option.defaultValue 100_000_000L
                    |> Nullable))
        
        builder.Services.AddSingleton<HomeDashboardService>()
        builder.Services.AddSingleton<GameFetcherService>()
        builder.Services.AddSingleton<ReportManager>()
        builder.Services.AddSingleton<ReportProcessor>()
        
        // These all write to the database, and the fetcher also calls BGG
        if not ReadOnly then
            builder.Services.AddHostedService<HomeDashboardService>(_.GetRequiredService<HomeDashboardService>())
            builder.Services.AddHostedService<GameFetcherService>(_.GetRequiredService<GameFetcherService>())
            builder.Services.AddHostedService<ReportProcessor>(_.GetRequiredService<ReportProcessor>()) |> ignore
            builder.Services.AddHostedService<FinderCacheService>() |> ignore
            builder.Services.AddHostedService<DbCacheCleanupService>() |> ignore
            
        builder.Services.AddSingleton<AppMetricsService>()
        builder.Services.AddHostedService<AppMetricsService>(_.GetRequiredService<AppMetricsService>())
        builder.Services.AddScoped<LookUpController>()
        builder.Services.AddScoped<GameController>()
        builder.Services.AddScoped<LoginController>()
        builder.Services.AddScoped<ReportController>()
        builder.Services.AddScoped<FinderController>()
        builder.Services.AddScoped<SpeedController>()
        
        let app = builder.Build()

        // Otherwise a missing DSN looks the same as having no errors
        if sentryDsn.IsSome then
            app.Logger.LogInformation("Error reporting to Sentry is on")
        else
            app.Logger.LogInformation("Error reporting to Sentry is off, since SentryDsn isn't set")

        if not (builder.Environment.IsDevelopment()) then
            app.UseHsts() |> ignore
        
        app.UseHttpsRedirection()
        
        app.UseHttpMetrics()

        app.UseStaticFiles()
        
        app.UseAntiforgery()
        
        if ReadOnly then
            app.Logger.LogWarning("Read-only mode: BGG fetching, migrations and all database writes are off")
            
            dbSettings.LitestreamReplicaUrl
            |> Option.iter (fun url ->
                // Only the location, in case a query parameter holds something private
                let location = url.Split('?')[0]
                app.Logger.LogWarning("Reading the database from the Litestream replica at {Location}", location))
            
            // Other POSTs write (refresh, reports, registration), so refuse them. Logging in only reads the user, since
            // AppUserStore has no lockout or security stamp store, and logging out only clears the cookie.
            app.Use(fun (context: HttpContext) (next: RequestDelegate) ->
                let request = context.Request

                if HttpMethods.IsGet(request.Method)
                   || HttpMethods.IsHead(request.Method)
                   || HttpMethods.IsOptions(request.Method)
                   || (HttpMethods.IsPost(request.Method)
                       && (request.Path = PathString("/login") || request.Path = PathString("/logout"))) then
                    next.Invoke(context)
                else
                    context.Response.StatusCode <- StatusCodes.Status503ServiceUnavailable
                    context.Response.Headers.RetryAfter <- StringValues("3600")
                    context.Response.WriteAsync("GameTime is in read-only mode."))
            |> ignore
        
        app.MapGet("/", Func<FinderController, HttpContext, Task<IResult>>(fun controller context ->
            controller.Page(context)))
        
        app.MapMethods("/", ["HEAD"], Func<IResult>(fun () -> Results.Ok()))

        app.MapGet(
            "/game/{id}",
            Func<int, GameController, HttpContext, Task<IResult>>(fun id controller context ->
                controller.Listing(id = id)))
        
        app.MapGet("/game/{id}/search-result", Func<int, GameController, Task<IResult>>(fun id controller ->
            controller.SearchResult(id = id)))

        app.MapMethods("/game/{id}", ["HEAD"], Func<int, GameController, Task<IResult>>(fun id controller ->
            controller.ListingHead(id = id)))
        
        app.MapPost("/game/{id}/refresh", Func<int, GameFetcherService, AppConfig, HttpContext, IResult>(fun id fetcher config context ->
            fetcher.EnqueueRefresh(id)
            context.Response.Headers.Location = StringValues($"{config.PathBase}/game/{id}")
            Results.StatusCode(303)))
        
        app.MapGet("/lookup", Func<LookUpController, Task<IResult>>(_.Index()))

        app.MapMethods("/lookup", ["HEAD"], Func<IResult>(fun () -> Results.Ok()))

        // The finder's address before it became the front page, kept for links to searches
        app.MapMethods("/find", ["GET"; "HEAD"], Func<HttpContext, AppConfig, IResult>(fun context config ->
            Results.Redirect($"{config.PathBase}/{context.Request.QueryString}")))

        app.MapGet("/find/results", Func<FinderController, HttpContext, Task<IResult>>(fun controller context ->
            controller.Results(context)))

        app.MapGet("/speed", Func<SpeedController, HttpContext, Task<IResult>>(fun controller context ->
            controller.Page(context)))

        app.MapMethods("/speed", ["HEAD"], Func<IResult>(fun () -> Results.Ok()))

        app.MapGet("/speed/results", Func<SpeedController, HttpContext, Task<IResult>>(fun controller context ->
            controller.Results(context)))

        app.MapGet("/speed/games", Func<SpeedController, HttpContext, Task<IResult>>(fun controller context ->
            controller.Games(string context.Request.Query["q"])))

        app.MapGet("/speed/user-plays", Func<SpeedController, HttpContext, Task<IResult>>(fun controller context ->
            controller.UserPlays(string context.Request.Query["username"])))

        app.MapGet("/login", AsDelegate(fun (c: LoginController) -> c.Form))
        app.MapMethods("/login", ["HEAD"], Func<IResult>(fun () -> Results.Ok()))
       
        app.MapGet("/report", AsDelegate(fun (c: ReportController) -> c.ReportForm))
            .RequireAuthorization()
            
        app.MapGet("/report/{id}", AsDelegate2(fun (c: ReportController) context (id: Guid) -> c.WaitForReport(context, id)))
            .RequireAuthorization()
       
        app.MapPost("/report", AsDelegate(fun (c: ReportController) -> c.RunReport))
            .RequireAuthorization()
            .AddEndpointFilterFactory(AntiforgeryFilterFactory.Invoke)
        
        app.MapPost("/logout", Func<SignInManager<AppUser>, HttpContext, AppConfig, Task<IResult>>(fun signInManager context config ->
            task {
                do! signInManager.SignOutAsync()
                context.Response.Headers.Location = StringValues($"{config.PathBase}/login?logout=true")
                return Results.StatusCode(303)   
            }))
        
        app.MapIdentityApi<AppUser>()
            .AddEndpointFilterFactory(AntiforgeryFilterFactory.Invoke)
            
        using (app.Services.CreateScope()) (fun scope ->
            use db = scope.ServiceProvider.GetRequiredService<DbContext>()
            use conn = db.GetConnection()
            if ReadOnly then
                // Migrations write, so refuse to start on a database that still needs them
                MigrationRunner.initWithoutMigrating conn
            else
                // The server can't start without these, so wait out a locked database instead of failing
                conn.DefaultTimeout <- 300
                let migrate () = MigrationRunner.safeInit conn

                if MigrationRunner.needsMigration conn then
                    MaintenanceServer.runDuring args PathBase migrate
                else
                    migrate ())

        app.Run()

        exitCode
