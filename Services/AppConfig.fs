namespace GameTime.Services

type AppConfig =
    { PathBase: string
      BggFrontendToken: string
      BggBackendToken: string
      /// when set, nothing is fetched from BGG and nothing is written to the database
      ReadOnly: bool }