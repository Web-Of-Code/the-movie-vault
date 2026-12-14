# The Movie Vault

A portable, controller-driven library for your own films and shows.

**Download:** [latest release](https://github.com/Web-Of-Code/the-movie-vault/releases/latest) · **Platform:** Windows · **Licence:** MIT · **More apps:** [Web of Code](https://github.com/Web-Of-Code)

> The Windows builds are not code-signed yet. If SmartScreen warns, choose **More info**, then **Run anyway**.

## Built with

C#, WinUI 3, .NET 10, LibVLC.

## Build from source

1. Install the .NET 10 SDK and Visual Studio 2022 with the Windows App SDK workload.
2. `dotnet build TheMovieVault.slnx -c Release`; `dotnet test TheMovieVault.slnx` runs the tests.

## Notes

- No films or shows come with the app. It ships one starter pack, `packs\classics` (public-domain titles, no media): add your own copies, or copy the pack to describe your own films.
- Titles, posters and descriptions come from TMDB with your own free TMDB API key (Settings, or the `TMDB_API_KEY` environment variable). This product uses the TMDB API but is not endorsed or certified by TMDB.
- The test suite uses a small sample pack under `tests/Vault.Tests/TestPacks` (titles and years only).
- Third-party projects and their licences: `THIRD-PARTY-NOTICES.md`.

## Licence

MIT. Free, as-is, no warranty.
