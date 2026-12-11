using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using NuGet.Configuration;
using NuGet.PackageManagement;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using NUnit.Framework;
using static NuGet.Frameworks.FrameworkConstants;

namespace UnityNuGet.Tests
{
    public class RegistryTests
    {
        private static readonly RegistryOptions s_registryOptions = new() { RegistryFilePath = "registry.json" };

        [Test]
        [TestCase("scriban")]
        [TestCase("Scriban")]
        public async Task Make_Sure_That_The_Registry_Is_Case_Insensitive(string packageName)
        {
            LoggerFactory loggerFactory = new();
            loggerFactory.AddProvider(new FakeLoggerProvider());

            Registry registry = new(loggerFactory, Options.Create(s_registryOptions));

            await registry.StartAsync(CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(registry.TryGetValue(packageName, out RegistryEntry? result), Is.True);
                Assert.That(result, Is.Not.Null);
            }
        }

        [Test]
        public async Task Make_Sure_That_The_Order_In_The_Registry_Is_Respected()
        {
            LoggerFactory loggerFactory = new();
            loggerFactory.AddProvider(new FakeLoggerProvider());

            Registry registry = new(loggerFactory, Options.Create(s_registryOptions));

            await registry.StartAsync(CancellationToken.None);

            string[] originalPackageNames = [.. registry.Select(r => r.Key)];
            string[] sortedPackageNames = [.. originalPackageNames.OrderBy(p => p)];

            Assert.That(originalPackageNames, Is.EqualTo(sortedPackageNames));
        }

        [Test]
        public async Task Ensure_That_Packages_Already_Included_In_Net_Standard_Are_not_Included_In_The_Registry()
        {
            LoggerFactory loggerFactory = new();
            loggerFactory.AddProvider(new FakeLoggerProvider());

            Registry registry = new(loggerFactory, Options.Create(s_registryOptions));

            await registry.StartAsync(CancellationToken.None);

            string[] packageNames = [.. registry.Select(r => r.Key).Where(DotNetHelper.IsNetStandard20Assembly)];

            Assert.That(packageNames, Is.Empty);
        }

        [Test]
        public async Task CanParse_PackageWithRuntimes()
        {
            NuGetConsoleTestLogger logger = new();
            SourceCacheContext cache = new();
            ISettings settings = Settings.LoadDefaultSettings(root: null);
            SourceRepository repository = Repository.Factory.GetCoreV3("https://api.nuget.org/v3/index.json");

            // Fetch a package that has runtime overrides as described here: https://learn.microsoft.com/en-us/nuget/create-packages/supporting-multiple-target-frameworks
            DownloadResourceResult downloadResult = await PackageDownloader.GetDownloadResourceResultAsync(
                    [repository],
                    new PackageIdentity("System.Security.Cryptography.ProtectedData", new NuGetVersion(6, 0, 0)),
                    new PackageDownloadContext(cache),
                    SettingsUtility.GetGlobalPackagesFolder(settings),
                    logger, CancellationToken.None);

            // Make sure we have runtime libraries
            List<(string file, UnityOs, UnityCpu?)> runtimeLibs = await RuntimeLibraries
                .GetSupportedRuntimeLibsAsync(downloadResult.PackageReader!, CommonFrameworks.NetStandard20, NullLogger<RegistryCache>.Instance)
                .ToListAsync();
            Assert.That(runtimeLibs, Is.Not.Empty);

            // Make sure these runtime libraries are only for Windows
            PlatformDefinition platformDefs = PlatformDefinition.CreateAllPlatforms();
            PlatformDefinition? win = platformDefs.Find(UnityOs.Windows);
            foreach ((string file, UnityOs os, UnityCpu? cpu) in runtimeLibs)
            {
                Assert.That(platformDefs.Find(os, cpu), Is.EqualTo(win));
            }

            // Get the lib files
            IEnumerable<FrameworkSpecificGroup> versions = await downloadResult.PackageReader!.GetLibItemsAsync(CancellationToken.None);
            IEnumerable<(FrameworkSpecificGroup, RegistryTargetFramework)> closestVersions = NuGetHelper.GetClosestFrameworkSpecificGroups(
                versions,
                [
                    new()
                    {
                        Framework = CommonFrameworks.NetStandard20,
                    },
                ]);
            HashSet<string> libFiles = [.. closestVersions
                .Single()
                .Item1.Items
                .Select(i => Path.GetFileName(i))];

            // Make sure the runtime files fully replace the lib files (note that this is generally not a requirement)
            HashSet<string> runtimeFiles = [.. runtimeLibs.Select(l => Path.GetFileName(l.file))];

            Assert.That(libFiles.SetEquals(runtimeFiles), Is.True);
        }

        [Test]
        public async Task CanParse_PackageWithOsxUniversalNative()
        {
            NuGetConsoleTestLogger logger = new();
            SourceCacheContext cache = new();
            ISettings settings = Settings.LoadDefaultSettings(root: null);
            SourceRepository repository = Repository.Factory.GetCoreV3("https://api.nuget.org/v3/index.json");

            // Fetch a package that has osx (Universal Binary) native libraries
            // Example: MongoDB.Libmongocrypt or similar packages with runtimes/osx/native/*.dylib
            DownloadResourceResult downloadResult = await PackageDownloader.GetDownloadResourceResultAsync(
                    [repository],
                    new PackageIdentity("MongoDB.Libmongocrypt", new NuGetVersion(1, 11, 0)),
                    new PackageDownloadContext(cache),
                    SettingsUtility.GetGlobalPackagesFolder(settings),
                    logger, CancellationToken.None);

            // Make sure we have native libraries for osx (Universal Binary)
            List<(string file, string[] folders, UnityOs os, UnityCpu cpu)> nativeLibs = await NativeLibraries
                .GetSupportedNativeLibsAsync(downloadResult.PackageReader!, NullLogger<RegistryCache>.Instance)
                .ToListAsync();

            // Should have at least one osx native library
            Assert.That(nativeLibs, Is.Not.Empty);

            // Make sure we have osx native libraries with AnyCpu (Universal Binary)
            PlatformDefinition platformDefs = PlatformDefinition.CreateAllPlatforms();
            PlatformDefinition? osxUniversal = platformDefs.Find(UnityOs.OSX, UnityCpu.AnyCpu);
            Assert.That(osxUniversal, Is.Not.Null, "OSX Universal Binary platform definition should exist");

            bool hasOsxUniversal = nativeLibs.Any(lib => lib.os == UnityOs.OSX && lib.cpu == UnityCpu.AnyCpu);
            Assert.That(hasOsxUniversal, Is.True, "Should have at least one osx Universal Binary native library");
        }

        static async Task<TestCaseData[]> AllRegistries()
        {
            LoggerFactory loggerFactory = new();
            loggerFactory.AddProvider(new FakeLoggerProvider());

            Registry registry = new(loggerFactory, Options.Create(s_registryOptions));

            NuGetConsoleTestLogger logger = new();

            await registry.StartAsync(CancellationToken.None);

            SourceCacheContext cache = new();
            SourceRepository repository = Repository.Factory.GetCoreV3("https://api.nuget.org/v3/index.json");
            PackageMetadataResource? resource = await repository.GetResourceAsync<PackageMetadataResource>();

            RegistryTargetFramework[] nuGetFrameworks =
            [
                new() { Framework = CommonFrameworks.NetStandard20 },
                new() { Framework = CommonFrameworks.NetStandard21 },
            ];

            string[] excludedPackages = [
                // It has too many versions, the minimum version is lifted so as not to process so many versions
                @"Akka.*",
                // All versions target "Any" and not .netstandard2.0 / 2.1
                // It has too many versions, the minimum version is lifted so as not to process so many versions
                @"AWSSDK.*",
                // They have recently released a version with an old version numbering (0.0.1110)
                @"Castle.Core",
                // Versions < 0.105.0 depend on a package (RBush) that doesn't ship .netstandard2.0.
                @"ClosedXML",
                // It has too many versions, the minimum version is lifted so as not to process so many versions
                @"CSharpFunctionalExtensions",
                // It has too many versions, the minimum version is lifted so as not to process so many versions
                @"CsvHelper",
                // Version < 1.0.26 depends on Microsoft.Windows.Compatibility, this one has tons of dependencies that don't target .netstandard2.0. And one of them is System.Speech that doesn't work in Unity.
                @"Dapplo.Windows.Common",
                @"Dapplo.Windows.Input",
                @"Dapplo.Windows.Messages",
                @"Dapplo.Windows.User32",
                // Some versions between 5.6.4 and 6.3.0 doesn't ship .netstandard2.0.
                @"Elasticsearch.Net",
                // It has too many versions, the minimum version is lifted so as not to process so many versions
                @"Google.Apis.AndroidPublisher.v3",
                // It has too many versions, the minimum version is lifted so as not to process so many versions
                @"Google.Apis.Drive.v3",
                // It has too many versions, the minimum version is lifted so as not to process so many versions
                @"Google.Apis.Script.v1",
                // It has too many versions, the minimum version is lifted so as not to process so many versions
                @"Google.Apis.Sheets.v4",
                // Version 3.1.8 has dependency on `Panic.StringUtils` which doesn't support .netstandard2.0 or 2.1. Rest of versions are fine.
                @"GraphQL.Client.Serializer.Newtonsoft",
                // Version 3.1.8 has dependency on `Panic.StringUtils` which doesn't support .netstandard2.0 or 2.1. Rest of versions are fine.
                @"GraphQL.Client.Serializer.SystemTextJson",
                // It takes up a lot of space, the minimum version is lifted so as not to process so many versions
                @"HtmlAgilityPack",
                // Version 3.0.0 has a dependency on MasterMemory.SourceGenerator that no longer exists
                @"MasterMemory",
                // Although 2.x targets .netstandard2.0 it has an abandoned dependency (Remotion.Linq) that does not target .netstandard2.0.
                // 3.1.0 is set because 3.0.x only targets .netstandard2.1.
                @"Microsoft.EntityFrameworkCore.*",
                // It takes up a lot of space, the minimum version is lifted so as not to process so many versions
                @"MiniExcel",
                // It takes up a lot of space, the minimum version is lifted so as not to process so many versions
                @"MongoDB.Libmongocrypt",
                // Monomod Versions < 18.11.9.9 depend on System.Runtime.Loader which doesn't ship .netstandard2.0.
                @"MonoMod.Utils",
                @"MonoMod.RuntimeDetour",
                // Versions < 2.0.0 depend on NAudio which doesn't ship .netstandard2.0.
                @"MumbleSharp",
                // It takes up a lot of space, the minimum version is lifted so as not to process so many versions
                @"Scriban",
                // It takes up a lot of space, the minimum version is lifted so as not to process so many versions
                @"Scrutor",
                // Versions < 3.2.1 depend on Nullable which doesn't ship .netstandard2.0.
                @"Serilog.Expressions",
                // < 3.0.0 versions target "Any" and not .netstandard2.0 / 2.1
                @"SQLitePCLRaw.lib.e_sqlite3",
                // Versions < 1.4.1 has dependencies on Microsoft.AspNetCore.*.
                @"StrongInject.Extensions.DependencyInjection",
                // It has too many versions, the minimum version is lifted so as not to process so many versions
                @"System.IO.Abstractions",
                // Versions < 4.6.0 in theory supports .netstandard2.0 but it doesn't have a lib folder with assemblies and it makes it fail.
                @"System.Private.ServiceModel",
                // Versions < 0.8.6 depend on LiteGuard, a deprecated dependency.
                @"Telnet",
                // It has too many versions, the minimum version is lifted so as not to process so many versions
                @"UnitsNet.*",
                // Most versions < 1.7.0 don't target .netstandard2.0
                @"XLParser",
                // Versions < 1.3.1 has dependencies on PolySharp
                @"Utf8StringInterpolation",
                // VYaml from 0.1.0 to 0.21.0 depends on packages that are no longer available on NuGet.org.
                @"VYaml",
                // Versions 2.0.0 has dependencies on Utf8StringInterpolation 1.3.0
                @"ZLogger"
            ];

            Regex excludedPackagesRegex = new(@$"^{string.Join('|', excludedPackages)}$");

            return [.. registry.Where(r => !r.Value.Analyzer && !r.Value.Ignored).OrderBy((pair) => pair.Key).Select((pair) =>
            {
                return new TestCaseData(
                    resource,
                    logger,
                    cache,
                    repository,
                    excludedPackagesRegex,
                    nuGetFrameworks,
                    pair.Key,
                    pair.Value.IncludePrerelease,
                    pair.Value.IncludeUnlisted,
                    pair.Value.Version).SetArgDisplayNames(pair.Key, pair.Value.Version!.ToString());
            })];
        }

        const int MaxAllowedVersions = 100;

        [TestCaseSource(nameof(AllRegistries))]
        public async Task Ensure_Min_Version_Is_Correct_Ignoring_Analyzers_And_Native_Libs(PackageMetadataResource resource,
            NuGetConsoleTestLogger logger,
            SourceCacheContext cache,
            SourceRepository repository,
            Regex excludedPackagesRegex,
            RegistryTargetFramework[] nuGetFrameworks,
            string packageId,
            bool includePrerelease,
            bool includeUnlisted,
            VersionRange versionRange)
        {
            IEnumerable<IPackageSearchMetadata> dependencyPackageMetas = await resource.GetMetadataAsync(
                packageId,
                includePrerelease,
                includeUnlisted,
                cache,
                logger,
                CancellationToken.None);

            IPackageSearchMetadata[] versions = [.. dependencyPackageMetas.Where(v => versionRange!.Satisfies(v.Identity.Version))];
            Warn.If(versions, Has.Length.GreaterThan(MaxAllowedVersions));

            if (excludedPackagesRegex.IsMatch(packageId))
                return;

            PackageIdentity? packageIdentity = NuGetHelper.GetMinimumCompatiblePackageIdentity(dependencyPackageMetas, nuGetFrameworks, includeAny: false);

            if (packageIdentity != null)
            {
                Assert.That(versionRange!.MinVersion, Is.EqualTo(packageIdentity.Version), $"Package {packageId}");
            }
            else
            {
                ISettings settings = Settings.LoadDefaultSettings(root: null);

                DownloadResourceResult downloadResult = await PackageDownloader.GetDownloadResourceResultAsync(
                        [repository],
                        new PackageIdentity(packageId, versionRange!.MinVersion),
                        new PackageDownloadContext(cache),
                        SettingsUtility.GetGlobalPackagesFolder(settings),
                        logger, CancellationToken.None);

                bool hasNativeLib = await NativeLibraries.GetSupportedNativeLibsAsync(downloadResult.PackageReader!, NullLogger<RegistryCache>.Instance).AnyAsync();
                Assert.That(hasNativeLib, packageId);
            }
        }
    }
}
