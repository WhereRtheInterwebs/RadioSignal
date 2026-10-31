# Running the app

When running RadioSignalUI for testing, never use the default `http`/`https` profiles (ports 5206/7028 are used by the user's Visual Studio session). Use the `claude` launch profile on port 5306:

    dotnet run --project RadioSignalUI --launch-profile claude
