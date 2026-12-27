namespace GameTime.Services

type AppConfig =
    { PathBase: string
      BggFrontendToken: string
      BggBackendToken: string
      /// milliseconds to wait between requests to BGG, until a 429 raises it; never 0, since doubling that does nothing
      BggRequestDelay: int
      /// when set, nothing is fetched from BGG and nothing is written to the database
      ReadOnly: bool }