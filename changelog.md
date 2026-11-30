# Changelog

Functional changes from the Git history, grouped by release tag. Package additions and dependency updates are omitted.

## 0.91.0

- Reuse a signed package when its unsigned content has not changed (#829).
- Improve registry-cache logging and error handling (#835).

## 0.89.0

- Support NuGet metapackages and native-only packages (#826).

## 0.85.0

- Allow package-signing rules to filter which packages are signed (#733).

## 0.83.0

- Add package signing (#684).

## 0.82.0

- Fix zero-byte binary entries in generated UPM archives (#672).

## 0.78.0

- Support macOS Universal Binary native libraries (#625).

## 0.76.0

- Allow the server to continue serving when dependencies are missing (#617).

## 0.68.0

- Expose NuGet package release notes in the registry (#542).

## 0.67.0

- Log packages that cannot be found (#530).

## 0.66.0

- Allow an empty package-name suffix.

## 0.65.0

- Load `nuget.config` from the working directory (#527).
- Support custom package keywords (#525).

## 0.61.0

- Support embedded analyzers (#501).

## 0.58.0

- Fix the published date for unlisted packages (#469).

## 0.57.0

- Allow including unlisted packages (#463).

## 0.55.0

- Replace the MVC controller with Minimal APIs, switch JSON handling to `System.Text.Json`, add configurable package filtering, and add partial AOT support (#442).
- Allow prerelease package versions (#449).

## 0.54.0

- Allow configuring the path to `registry.json` (#439).

## 0.35.0

- Filter assemblies according to the Roslyn version supported by Unity (#255).

## 0.33.0

- Use NuGet publish times.
- Fix invalid Unity `.meta` files and populate the generated package `displayName`.

## 0.31.0

- Handle runtime DLLs and improve platform-specific library and metadata generation.
- Improve Roslyn analyzer handling.
- Make generated archives reproducible.

## 0.27.0

- Avoid downloading NuGet packages when the registry cache is already up to date; optimize package conversion.

## 0.25.0

- Improve dependency resolution, including NuGet version handling, case-insensitive dependency names, and .NET Standard 2.0 compatibility.
- Fix the registry API loop limit.

## 0.21.0

- Improve cache reporting and logging.

## 0.20.0

- Report package-processing failures as warnings so they do not make the server unavailable.
- Support native-only packages.

## 0.19.0

- Allow packages to be served from multiple NuGet repositories.

## 0.15.0

- Include native libraries in generated packages.
- Skip files without `.meta` files and avoid creating duplicate folder entries.

## 0.14.0

- Create target-framework folder `.meta` files only when the folders contain files.

## 0.13.0

- Support Roslyn analyzer packages and custom assembly define constraints.
- Fix Azure storage running out of space.

## 0.12.0

- Strip Windows newlines from generated DLL `.meta` files.

## 0.11.0

- Add configurable server URL, Unity scope/version, package-name suffix, package storage path, update interval, target framework, and Unity define constraints.
- Support .NET Standard 2.1, fall back to .NET Standard 2.0 when needed, and avoid conflicts with assemblies already included by Unity.

## 0.8.2

- Recover from an invalid SHA1 state.

## 0.8.1

- Fix .NET Standard 2.0 packages with no .NET Standard 2.0 binaries (#27).

## 0.8.0

- Support four-component package versions.

## 0.6.2

- Fix JSON serialization for .NET Core 3.1.

## 0.6.1

- Fix web server startup and routing.

## 0.6.0

- Fix plugin loading on Linux.

## 0.3.0

- Generate stable GUIDs for Unity `.asmdef` and `.meta` files across package versions.

## 0.1.1

- Add the root route to avoid 404 responses.
