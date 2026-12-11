using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.PackageManagement;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using NUglify.Html;
using UnityNuGet.Npm;

namespace UnityNuGet
{
    /// <summary>
    /// Main class used to build the unity packages and create the NPM object responses.
    /// </summary>
    public class RegistryCache : IDisposable
    {
        public static readonly bool IsRunningAsContinuousIntegration = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));

        // Change this version number if the content of the packages are changed by an update of this class
        private const string CurrentRegistryVersion = "1.9.2";

        private static readonly Encoding s_utf8EncodingNoBom = new UTF8Encoding(false, false);

        public static readonly string LoggerCategoryName = typeof(RegistryCache).FullName!;

        private readonly Registry _registry;
        private readonly string _rootPersistentFolder;
        private readonly Uri _rootHttpUri;
        private readonly string _unityScope;
        private readonly string _minimumUnityVersion;
        private readonly string _packageNameNuGetPostFix;
        private readonly string[] _packageKeywords;
        private readonly RegistryTargetFramework[] _targetFrameworks;
        private readonly RoslynAnalyzerVersion[] _roslynAnalyzerVersions;
        private readonly NuGet.Common.ILogger _nuGetLogger;
        private readonly ILogger<RegistryCache> _logger;
        private readonly ISettings _settings;
        private readonly IEnumerable<SourceRepository> _sourceRepositories;
        private readonly SourceCacheContext _sourceCacheContext;
        private readonly NpmPackageRegistry _npmPackageRegistry;
        private readonly UnityPackageSigner _unityPackageSigner;
        private readonly bool _canSignPackages;

        public RegistryCache(Registry registry, RegistryCache registryCache, UnityPackageSigner unityPackageSigner) : this(
            registry,
            registryCache._rootPersistentFolder,
            registryCache._rootHttpUri,
            registryCache._unityScope,
            registryCache._minimumUnityVersion,
            registryCache._packageNameNuGetPostFix,
            registryCache._packageKeywords,
            registryCache._targetFrameworks,
            registryCache._roslynAnalyzerVersions,
            registryCache._nuGetLogger,
            registryCache._logger,
            unityPackageSigner)
        {
        }

        public RegistryCache(
            Registry registry,
            string rootPersistentFolder,
            Uri rootHttpUri,
            string unityScope,
            string minimumUnityVersion,
            string packageNameNuGetPostFix,
            string[] packageKeywords,
            RegistryTargetFramework[] targetFrameworks,
            RoslynAnalyzerVersion[] roslynAnalyzerVersions,
            NuGet.Common.ILogger nuGetLogger,
            ILogger<RegistryCache> logger,
            UnityPackageSigner unityPackageSigner)
        {
            _registry = registry;
            _rootPersistentFolder = rootPersistentFolder;
            _rootHttpUri = rootHttpUri;
            _unityScope = unityScope;
            _minimumUnityVersion = minimumUnityVersion;
            _packageNameNuGetPostFix = packageNameNuGetPostFix;
            _packageKeywords = packageKeywords;
            _targetFrameworks = targetFrameworks;
            _roslynAnalyzerVersions = roslynAnalyzerVersions;

            if (!Directory.Exists(_rootPersistentFolder))
            {
                Directory.CreateDirectory(_rootPersistentFolder);
            }

            // Force NuGet packages to be in the same directory to avoid storage full on CI.
            if (IsRunningAsContinuousIntegration)
            {
                string nugetFolder = Path.Combine(_rootPersistentFolder, ".nuget");

                Environment.SetEnvironmentVariable("NUGET_PACKAGES", nugetFolder);
            }

            _settings = Settings.LoadDefaultSettings(root: Directory.GetCurrentDirectory());

            var sourceRepositoryProvider = new SourceRepositoryProvider(new PackageSourceProvider(_settings), Repository.Provider.GetCoreV3());

            _sourceRepositories = sourceRepositoryProvider.GetRepositories();
            _nuGetLogger = nuGetLogger;
            _logger = logger;
            _unityPackageSigner = unityPackageSigner;

            // Initialize target framework
            foreach (RegistryTargetFramework registryTargetFramework in _targetFrameworks)
            {
                registryTargetFramework.Framework = NuGetFramework.Parse(registryTargetFramework.Name!);
            }

            _sourceCacheContext = new SourceCacheContext();
            _npmPackageRegistry = new NpmPackageRegistry();

            GlobalPackagesFolder = SettingsUtility.GetGlobalPackagesFolder(_settings);

            _canSignPackages = _unityPackageSigner.CanSign();

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "NuGet packages directory: {GlobalPackagesFolder}",
                    GlobalPackagesFolder);
            }
        }

        /// <summary>
        /// Gets or sets a regex filter (contains) on the NuGet package, case insensitive. Default is null (no filter).
        /// </summary>
        /// <remarks>
        /// This property is used for testing purpose only
        /// </remarks>
        public string? Filter { get; set; }

        public string GlobalPackagesFolder { get; }

        /// <summary>
        /// OnProgress event (number of packages initialized, total number of packages)
        /// </summary>
        public EventHandler<RegistryProgressEventArgs> OnProgress = (sender, e) => { };

        /// <summary>
        /// Get all packages registered.
        /// </summary>
        /// <returns>A list of packages registered</returns>
        public NpmPackageListAllResponse All()
        {
            return _npmPackageRegistry.ListedPackageInfos;
        }

        /// <summary>
        /// Get a specific package for the specified package id.
        /// </summary>
        /// <param name="packageId"></param>
        /// <returns>A npm package or null if not found</returns>
        public NpmPackage? GetPackage(string packageId)
        {
            ArgumentNullException.ThrowIfNull(packageId);
            _npmPackageRegistry.Packages.TryGetValue(packageId, out NpmPackage? package);
            return package;
        }

        /// <summary>
        /// Gets the path for the specified package file to download
        /// </summary>
        /// <param name="packageFileName">The name of the package to download</param>
        /// <returns>The file path of the package on the disk</returns>
        public string GetPackageFilePath(string packageFileName)
        {
            ArgumentNullException.ThrowIfNull(packageFileName);
            packageFileName = packageFileName.Replace("/", packageFileName.Replace(".", string.Empty));
            string packageFilePath = Path.Combine(_rootPersistentFolder, packageFileName);
            return packageFilePath;
        }

        /// <summary>
        /// Build the registry cache.
        /// </summary>
        /// <returns><see langword="true"/> when the cache was built without errors.</returns>
        public async Task<bool> Build(CancellationToken cancellationToken = default)
        {
            try
            {
                return await BuildInternal(cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Unexpected error while building the registry cache");

                return false;
            }
        }

        private async Task<IEnumerable<IPackageSearchMetadata>?> GetMetadataFromSources(
            string packageName,
            bool includeUnlisted,
            bool includePrerelease,
            CancellationToken cancellationToken = default)
        {
            foreach (SourceRepository source in _sourceRepositories)
            {
                PackageMetadataResource? packageMetadataResource = await source.GetResourceAsync<PackageMetadataResource>(cancellationToken);

                IEnumerable<IPackageSearchMetadata> result = await packageMetadataResource!.GetMetadataAsync(
                    packageName,
                    includePrerelease,
                    includeUnlisted,
                    _sourceCacheContext,
                    _nuGetLogger,
                    cancellationToken);

                if (result.Any())
                {
                    return result;
                }
            }

            return null;
        }

        private async Task<DownloadResourceResult> GetPackageDownloadResourceResult(
            PackageIdentity packageIdentity,
            CancellationToken cancellationToken = default)
        {
            return await PackageDownloader.GetDownloadResourceResultAsync(
                _sourceRepositories,
                packageIdentity,
                new PackageDownloadContext(_sourceCacheContext),
                GlobalPackagesFolder,
                _nuGetLogger,
                cancellationToken);
        }

        /// <summary>
        /// For each package in our registry.json, query NuGet, extract package metadata, and convert them to unity packages.
        /// </summary>
        private async Task<bool> BuildInternal(CancellationToken cancellationToken = default)
        {
            bool hasErrors = false;
            string versionPath = Path.Combine(_rootPersistentFolder, "version.txt");
            bool forceUpdate = !File.Exists(versionPath) || await File.ReadAllTextAsync(versionPath, cancellationToken) != CurrentRegistryVersion;

            if (forceUpdate)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation(
                        "Registry version changed to {RegistryVersion} - Regenerating all packages",
                        CurrentRegistryVersion);
                }

                // Clear the cache entirely
                _npmPackageRegistry.Reset();
            }

            Regex? regexFilter = !string.IsNullOrEmpty(Filter) ? new Regex(Filter, RegexOptions.IgnoreCase) : null;

            if (regexFilter != null)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation(
                        "Filtering with regex: {Filter}",
                        Filter);
                }
            }

            int progressCount = 0;

            foreach (KeyValuePair<string, RegistryEntry> packageDesc in _registry)
            {
                string packageName = packageDesc.Key;
                RegistryEntry packageEntry = packageDesc.Value;

                // Log progress count
                OnProgress(this, new RegistryProgressEventArgs(++progressCount, _registry.Count));

                // A package entry is ignored but allowed in the registry (case of Microsoft.CSharp)
                if (packageEntry.Ignored || (regexFilter != null && !regexFilter.IsMatch(packageName)))
                {
                    continue;
                }

                string packageId = packageName.ToLowerInvariant();
                string npmPackageId = $"{_unityScope}.{packageId}";
                NpmPackageCacheEntry? cacheEntry = null;
                NpmPackage? npmPackage = null;
                NpmPackageInfo? npmPackageInfo = null;

                if (!forceUpdate && !_npmPackageRegistry.Packages.TryGetValue(npmPackageId, out npmPackage))
                {
                    if (TryReadPackageCacheEntry(packageId, out cacheEntry))
                    {
                        npmPackage = cacheEntry.Package!;
                        npmPackageInfo = cacheEntry.Info!;
                        _npmPackageRegistry.AddPackage(cacheEntry, packageEntry.Listed);
                    }
                }

                IEnumerable<IPackageSearchMetadata>? packageMetaIt = await GetMetadataFromSources(
                    packageName,
                    packageEntry.IncludeUnlisted,
                    packageEntry.IncludePrerelease,
                    cancellationToken);

                if (packageMetaIt == null)
                {
                    _logger.LogError(
                        "The package was not found in any registry: {PackageName}",
                        packageName);

                    hasErrors = true;

                    continue;
                }

                foreach (IPackageSearchMetadata? packageMeta in packageMetaIt)
                {
                    PackageIdentity packageIdentity = packageMeta.Identity;
                    // Update latest version
                    NuGetVersion currentVersion = packageIdentity.Version;
                    string npmCurrentVersion = GetNpmVersion(currentVersion);

                    if (packageEntry.Version == null || !packageEntry.Version.Satisfies(packageMeta.Identity.Version))
                    {
                        continue;
                    }

                    // If the package id is cached already, we don't need to generate it again
                    if (npmPackage != null && npmPackage.Versions.TryGetValue(npmCurrentVersion, out NpmPackageVersion? existingVersion))
                    {
                        // If the package tgz exists, we don't need to regenerate it again
                        var packageTgz = new FileInfo(GetUnityPackagePath(packageIdentity, existingVersion));
                        var packageSha1 = new FileInfo(GetUnityPackageSha1Path(packageIdentity, existingVersion));

                        if (packageTgz.Exists && packageTgz.Length > 0 && packageSha1.Exists && packageSha1.Length > 0)
                        {
                            continue;
                        }
                    }

                    var resolvedDependencyGroups = NuGetHelper.GetCompatiblePackageDependencyGroups(packageMeta.DependencySets, _targetFrameworks).ToList();

                    if (!packageEntry.Analyzer && resolvedDependencyGroups.Count == 0)
                    {
                        using DownloadResourceResult downloadResult = await GetPackageDownloadResourceResult(packageIdentity, cancellationToken);

                        bool hasNativeLib = await NativeLibraries
                            .GetSupportedNativeLibsAsync(downloadResult.PackageReader!, _logger)
                            .AnyAsync(cancellationToken);

                        if (!hasNativeLib)
                        {
                            _logger.LogWarning(
                                "The package `{PackageIdentity}` doesn't support `{TargetFrameworks}`",
                                packageIdentity,
                                string.Join(",", _targetFrameworks.Select(x => x.Name)));

                            continue;
                        }
                    }

                    npmPackage ??= new NpmPackage();
                    npmPackageInfo ??= new NpmPackageInfo();

                    bool update = !npmPackage.DistTags.TryGetValue("latest", out string? latestVersion)
                                 || (currentVersion > NuGetVersion.Parse(latestVersion))
                                 || forceUpdate;

                    if (update)
                    {
                        npmPackage.DistTags["latest"] = npmCurrentVersion;

                        npmPackageInfo.Versions.Clear();
                        npmPackageInfo.Versions[npmCurrentVersion] = "latest";

                        npmPackage.Id = npmPackageId;
                        npmPackage.License = packageMeta.LicenseMetadata?.License ?? packageMeta.LicenseUrl?.ToString();

                        npmPackage.Name = npmPackageId;
                        npmPackageInfo.Name = npmPackageId;

                        npmPackage.Description = packageMeta.Description;
                        npmPackageInfo.Description = packageMeta.Description;

                        npmPackageInfo.Author = packageMeta.Authors;
                        if (packageMeta.Owners != null)
                        {
                            npmPackageInfo.Maintainers.Clear();
                            npmPackageInfo.Maintainers.AddRange(SplitCommaSeparatedString(packageMeta.Owners));
                        }

                        if (packageMeta.Tags != null)
                        {
                            npmPackageInfo.Keywords.Clear();
                            npmPackageInfo.Keywords.AddRange(_packageKeywords);
                            npmPackageInfo.Keywords.AddRange(SplitCommaSeparatedString(packageMeta.Tags));
                        }
                    }

                    if (cacheEntry is null)
                    {
                        cacheEntry = new NpmPackageCacheEntry { Package = npmPackage, Info = npmPackageInfo };
                        _npmPackageRegistry.AddPackage(cacheEntry, packageEntry.Listed);
                    }

                    var npmVersion = new NpmPackageVersion
                    {
                        Id = $"{npmPackageId}@{npmCurrentVersion}",
                        Version = npmCurrentVersion,
                        Name = npmPackageId,
                        Description = packageMeta.Description,
                        Author = npmPackageInfo.Author,
                        DisplayName = packageMeta.Title + _packageNameNuGetPostFix,
                        Repository = npmPackage.Repository
                    };
                    npmVersion.Distribution.Tarball = new Uri(_rootHttpUri, $"{npmPackage.Id}/-/{GetUnityPackageFileName(packageIdentity, npmVersion)}");
                    npmVersion.Unity = _minimumUnityVersion;
                    npmPackage.Versions[npmVersion.Version] = npmVersion;

                    bool hasDependencyErrors = false;

                    foreach (PackageDependencyGroup? resolvedDependencyGroup in resolvedDependencyGroups)
                    {
                        foreach (PackageDependency? deps in resolvedDependencyGroup.Packages)
                        {
                            if (DotNetHelper.IsNetStandard20Assembly(deps.Id))
                            {
                                continue;
                            }

                            PackageDependency resolvedDeps = deps;

                            if (!_registry.TryGetValue(deps.Id, out RegistryEntry? packageEntryDep))
                            {
                                _logger.LogError(
                                    "The package `{PackageIdentity}` has a dependency on `{DependencyId}` which is not in the registry. You must add this dependency to the registry.json file.",
                                    packageIdentity,
                                    deps.Id);

                                hasErrors = true;
                                hasDependencyErrors = true;
                            }
                            else if (packageEntryDep.Ignored)
                            {
                                // A package that is ignored is not declared as an explicit dependency
                                continue;
                            }
                            else if (!deps.VersionRange.IsSubSetOrEqualTo(packageEntryDep.Version))
                            {
                                IEnumerable<IPackageSearchMetadata>? dependencyPackageMetaIt = await GetMetadataFromSources(
                                    deps.Id,
                                    packageEntryDep.IncludeUnlisted,
                                    packageEntryDep.IncludePrerelease,
                                    cancellationToken);
                                IPackageSearchMetadata[] dependencyPackageMetas = dependencyPackageMetaIt != null ? [.. dependencyPackageMetaIt] : [];

                                PackageDependency? packageDependency = null;

                                foreach (IPackageSearchMetadata? dependencyPackageMeta in dependencyPackageMetas)
                                {
                                    IEnumerable<PackageDependencyGroup> dependencyResolvedDependencyGroups = NuGetHelper.GetCompatiblePackageDependencyGroups(dependencyPackageMeta.DependencySets, _targetFrameworks, includeAny: false);

                                    if (dependencyResolvedDependencyGroups.Any())
                                    {
                                        _registry.TryGetValue(dependencyPackageMeta.Identity.Id, out RegistryEntry? registryEntry);

                                        NuGetVersion registryMinimumVersion = registryEntry?.Version?.MinVersion!;

                                        NuGetVersion newVersion = registryMinimumVersion > dependencyPackageMeta.Identity.Version ? registryMinimumVersion : dependencyPackageMeta.Identity.Version;

                                        packageDependency = new PackageDependency(dependencyPackageMeta.Identity.Id, new VersionRange(newVersion));

                                        break;
                                    }
                                }

                                if (packageDependency != null)
                                {
                                    if (deps.VersionRange.MinVersion! > packageDependency.VersionRange.MinVersion!)
                                    {
                                        packageDependency = new PackageDependency(packageDependency.Id, deps.VersionRange);
                                        resolvedDeps = packageDependency;
                                        continue;
                                    }
                                    else
                                    {
                                        resolvedDeps = packageDependency;

                                        _logger.LogWarning(
                                            "Overwriting dependency `{DependencyId} {DependencyVersionRange}` of the package `{PackageIdentity}` in favor of `{ResolvedDependencyId} {ResolvedDependencyVersionRange}` because it is not compatible with {TargetFrameworks}.",
                                            deps.Id,
                                            deps.VersionRange,
                                            packageIdentity,
                                            resolvedDeps.Id,
                                            resolvedDeps.VersionRange,
                                            string.Join(",", _targetFrameworks.Select(x => x.Name)));
                                    }
                                }
                                else
                                {
                                    _logger.LogWarning(
                                        "The version range `{DependencyVersionRange}` for the dependency `{DependencyId}` for the package `{PackageIdentity}` doesn't match the range allowed from the registry.json: `{RegistryVersionRange}`",
                                        deps.VersionRange,
                                        deps.Id,
                                        packageIdentity,
                                        packageEntryDep.Version);

                                    hasDependencyErrors = true;
                                    continue;
                                }
                            }

                            // Otherwise add the package as a dependency
                            string depsId = resolvedDeps.Id.ToLowerInvariant();
                            string key = $"{_unityScope}.{depsId}";

                            if (!npmVersion.Dependencies.ContainsKey(key))
                            {
                                npmVersion.Dependencies.Add(key, GetNpmVersion(resolvedDeps.VersionRange.MinVersion!));
                            }
                        }
                    }

                    // If we don't have any dependencies error, generate the package
                    if (!hasDependencyErrors)
                    {
                        using DownloadResourceResult downloadResult = await GetPackageDownloadResourceResult(packageIdentity, cancellationToken);

                        using PackageReaderBase packageReader = downloadResult.PackageReader!;

                        string releaseNotes = packageReader.NuspecReader.GetReleaseNotes();

                        if (!string.IsNullOrEmpty(releaseNotes))
                        {
                            npmVersion.Upm = new NpmPackageVersion.UpmPackageInfo
                            {
                                Changelog = releaseNotes,
                            };
                        }

                        // Update Repository metadata if necessary
                        RepositoryMetadata repoMeta = packageReader.NuspecReader.GetRepositoryMetadata();

                        if (repoMeta != null && repoMeta.Url != null && repoMeta.Commit != null && repoMeta.Type != null)
                        {
                            npmVersion.Repository = new NpmSourceRepository()
                            {
                                Revision = repoMeta.Commit,
                                Type = repoMeta.Type,
                                Url = repoMeta.Url,
                            };
                        }
                        else
                        {
                            npmVersion.Repository = null;
                        }

                        bool packageConverted = await ConvertNuGetToUnityPackageIfDoesNotExist(
                            packageIdentity,
                            npmPackageInfo,
                            npmVersion,
                            packageMeta,
                            packageReader,
                            forceUpdate,
                            packageEntry,
                            cancellationToken);

                        npmPackage.Time[npmCurrentVersion] = packageMeta.Published?.UtcDateTime ?? GetUnityPackageFileInfo(packageIdentity, npmVersion).CreationTimeUtc;

                        // Copy repository info if necessary
                        if (update)
                        {
                            npmPackage.Repository = npmVersion.Repository?.Clone();
                        }

                        // Update the cache entry
                        await WritePackageCacheEntry(packageId, cacheEntry, cancellationToken);

                        if (packageConverted && IsRunningAsContinuousIntegration)
                        {
                            string localPackagePath = Path.Combine(GlobalPackagesFolder, packageIdentity.Id.ToLowerInvariant(), packageIdentity.Version.ToString());

                            if (Directory.Exists(localPackagePath))
                            {
                                Directory.Delete(localPackagePath, true);

                                if (_logger.IsEnabled(LogLevel.Information))
                                {
                                    _logger.LogInformation(
                                        "The NuGet package cache folder has been deleted: {LocalPackagePath}",
                                        localPackagePath);
                                }
                            }
                            else
                            {
                                _logger.LogWarning(
                                    "The NuGet package cache folder could not be deleted because it does not exist: {LocalPackagePath}",
                                    localPackagePath);
                            }
                        }
                    }

                    // A version that has no package file cannot be installed, so
                    // drop it instead of publishing a null shasum that makes
                    // clients request a tarball that does not exist.
                    if (string.IsNullOrEmpty(npmVersion.Distribution.Shasum))
                    {
                        RemoveVersionWithoutPackage(npmPackage, npmPackageInfo, npmVersion.Version);

                        if (cacheEntry != null)
                        {
                            await WritePackageCacheEntry(packageId, cacheEntry, cancellationToken);
                        }
                    }
                }
            }

            if (forceUpdate)
            {
                await File.WriteAllTextAsync(
                    versionPath,
                    CurrentRegistryVersion,
                    cancellationToken);
            }

            return !hasErrors;
        }

        /// <summary>
        /// Removes a version that has no package file from the published metadata.
        /// </summary>
        internal static void RemoveVersionWithoutPackage(NpmPackage npmPackage, NpmPackageInfo npmPackageInfo, string version)
        {
            npmPackage.Versions.Remove(version);
            npmPackage.Time.Remove(version);
            npmPackageInfo.Versions.Remove(version);

            if (!npmPackage.DistTags.TryGetValue("latest", out string? latest) || latest != version)
            {
                return;
            }

            string? nextLatest = null;
            NuGetVersion? nextLatestVersion = null;

            foreach (string candidate in npmPackage.Versions.Keys)
            {
                if (!NuGetVersion.TryParse(candidate, out NuGetVersion? candidateVersion))
                {
                    continue;
                }

                if (nextLatestVersion == null || candidateVersion > nextLatestVersion)
                {
                    nextLatestVersion = candidateVersion;
                    nextLatest = candidate;
                }
            }

            if (nextLatest != null)
            {
                npmPackage.DistTags["latest"] = nextLatest;
            }
            else
            {
                npmPackage.DistTags.Remove("latest");
            }
        }

        // Unity only supports the SemVer format: https://docs.unity3d.com/6000.1/Documentation/Manual/upm-lifecycle.html
        internal static string GetNpmVersion(NuGetVersion currentVersion)
        {
            string npmCurrentVersion = $"{currentVersion.Major}.{currentVersion.Minor}.{currentVersion.Patch}";

            if (currentVersion.IsPrerelease || currentVersion.Revision != 0)
            {
                StringBuilder stringBuilder = new();

                if (currentVersion.Revision != 0)
                {
                    stringBuilder.Append(currentVersion.Revision);
                }

                if (currentVersion.IsPrerelease)
                {
                    if (stringBuilder.Length > 0)
                    {
                        stringBuilder.Append('.');
                    }

                    stringBuilder.Append(currentVersion.Release);
                }

                if (stringBuilder.Length > 0)
                {
                    stringBuilder.Insert(0, '-');
                }

                npmCurrentVersion += stringBuilder.ToString();
            }

            return npmCurrentVersion;
        }

        /// <summary>
        /// Converts a NuGet package to Unity package if not already
        /// </summary>
        internal async Task<bool> ConvertNuGetToUnityPackageIfDoesNotExist(
            PackageIdentity identity,
            NpmPackageInfo npmPackageInfo,
            NpmPackageVersion npmPackageVersion,
            IPackageSearchMetadata packageMeta,
            PackageReaderBase packageReader,
            bool forceUpdate,
            RegistryEntry packageEntry,
            CancellationToken cancellationToken = default)
        {
            // If we need to force the update, we delete the previous package+sha1 files.
            // Signed packages are kept on disk so the conversion can reuse the existing
            // signed artifact when the unsigned content did not change; forceUpdate alone
            // still forces the conversion to run.
            if (forceUpdate && (!_canSignPackages || !_unityPackageSigner.CanSign(identity.Id)))
            {
                DeleteUnityPackage(identity, npmPackageVersion);
            }

            if (forceUpdate || !IsUnityPackageValid(identity, npmPackageVersion) || !IsUnityPackageSha1Valid(identity, npmPackageVersion))
            {
                await ConvertNuGetPackageToUnity(
                    identity,
                    npmPackageInfo,
                    npmPackageVersion,
                    packageMeta,
                    packageReader,
                    packageEntry,
                    cancellationToken);

                return true;
            }
            else
            {
                npmPackageVersion.Distribution.Shasum = await ReadUnityPackageSha1(
                    identity,
                    npmPackageVersion,
                    cancellationToken);

                return false;
            }
        }

        /// <summary>
        /// Converts a NuGet package to a Unity package.
        /// </summary>
        internal async Task ConvertNuGetPackageToUnity(
            PackageIdentity identity,
            NpmPackageInfo npmPackageInfo,
            NpmPackageVersion npmPackageVersion,
            IPackageSearchMetadata packageMeta,
            PackageReaderBase packageReader,
            RegistryEntry packageEntry,
            CancellationToken cancellationToken = default)
        {
            string unityPackageFileName = GetUnityPackageFileName(identity, npmPackageVersion);
            string unityPackageFilePath = Path.Combine(_rootPersistentFolder, unityPackageFileName);
            string unsignedPackageFilePath = $"{unityPackageFilePath}.unsigned";
            bool packageFileWritten = false;

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "Converting NuGet package {PackageIdentity} to Unity `{UnityPackageFileName}`",
                    identity,
                    unityPackageFileName);
            }

            try
            {
                await using var memStream = new MemoryStream();

                await using (FileStream outStream = File.Create(unsignedPackageFilePath))
                await using (GZipStream gzipStream = new(outStream, CompressionLevel.Optimal))
                await using (TarWriter tarWriter = new(gzipStream))
                {
                    // Select the framework version that is the closest or equal to the latest configured framework version
                    IEnumerable<FrameworkSpecificGroup> versions = await packageReader.GetLibItemsAsync(cancellationToken);

                    IEnumerable<(FrameworkSpecificGroup, RegistryTargetFramework)> closestVersions = NuGetHelper.GetClosestFrameworkSpecificGroups(versions, _targetFrameworks);

                    var collectedItems = new Dictionary<FrameworkSpecificGroup, HashSet<RegistryTargetFramework>>();

                    foreach ((FrameworkSpecificGroup item, RegistryTargetFramework targetFramework) in closestVersions)
                    {
                        if (!collectedItems.TryGetValue(item, out HashSet<RegistryTargetFramework>? frameworksPerGroup))
                        {
                            frameworksPerGroup = [];
                            collectedItems.Add(item, frameworksPerGroup);
                        }
                        frameworksPerGroup.Add(targetFramework);
                    }

                    var platformDefs = PlatformDefinition.CreateAllPlatforms();
                    List<(string file, string[] folders, UnityOs os, UnityCpu cpu)> nativeFiles = await NativeLibraries
                        .GetSupportedNativeLibsAsync(packageReader, _logger)
                        .ToListAsync(cancellationToken);

                    if (!packageEntry.Analyzer && collectedItems.Count == 0)
                    {
                        bool hasManagedAssemblies = versions.SelectMany(x => x.Items)
                            .Any(x => x.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
                        bool hasCompatibleDependencies = NuGetHelper
                            .GetCompatiblePackageDependencyGroups(packageMeta.DependencySets, _targetFrameworks)
                            .Any(x => x.Packages.Any());

                        if (hasManagedAssemblies || (!hasCompatibleDependencies && nativeFiles.Count == 0))
                        {
                            throw new InvalidOperationException($"The package does not contain a compatible .NET assembly, compatible dependencies, or supported native libraries for {string.Join(",", _targetFrameworks.Select(x => x.Name))}");
                        }
                    }

                    bool isPackageNetStandard21Assembly = DotNetHelper.IsNetStandard21Assembly(identity.Id);
                    bool hasMultiNetStandard = collectedItems.Count > 1;
                    bool hasOnlyNetStandard21 = collectedItems.Count == 1 && collectedItems.Values.First().All(x => x.Name == "netstandard2.1");

                    // https://learn.microsoft.com/en-us/nuget/api/registration-base-url-resource#catalog-entry
                    // Unlisted packages published value is set to 1900
                    DateTime modTime = packageMeta.IsListed ? packageMeta.Published?.DateTime ?? DateTime.UnixEpoch : DateTime.UnixEpoch;

                    if (isPackageNetStandard21Assembly)
                    {
                        if (_logger.IsEnabled(LogLevel.Information))
                        {
                            _logger.LogInformation(
                                "Package {PackageId} is a system package for netstandard2.1 and will be only used for netstandard 2.0",
                                identity.Id);
                        }
                    }

                    // There are packages that have embedded analyzers, e.g.: CommunityToolkit.Mvvm
                    await TryToWriteAnalyzerFiles(
                        packageReader,
                        identity,
                        tarWriter,
                        memStream,
                        modTime,
                        cancellationToken);

                    if (packageEntry.Analyzer)
                    {
                        // Write analyzer asmdef
                        // Check Analyzer Scope section: https://docs.unity3d.com/Manual/roslyn-analyzers.html
                        UnityAsmdef analyzerAsmdef = CreateAnalyzerAmsdef(identity);
                        string analyzerAsmdefAsJson = await analyzerAsmdef.ToJson(
                            UnityNuGetJsonSerializerContext.Default.UnityAsmdef,
                            cancellationToken);
                        string analyzerAsmdefFileName = $"{identity.Id}.asmdef";

                        await WriteTextFileToTar(
                            tarWriter,
                            analyzerAsmdefFileName,
                            analyzerAsmdefAsJson,
                            modTime,
                            cancellationToken);
                        await WriteTextFileToTar(
                            tarWriter,
                            $"{analyzerAsmdefFileName}.meta",
                            UnityMeta.GetMetaForExtension(GetStableGuid(identity, analyzerAsmdefFileName), ".asmdef")!,
                            modTime,
                            cancellationToken);

                        // Write empty script (Necessary to compile the asmdef file)
                        string emptyScriptContent = UnityScript.GetEmptyScript();
                        const string emptyScriptFileName = "EmptyScript.cs";

                        await WriteTextFileToTar(
                            tarWriter,
                            emptyScriptFileName,
                            emptyScriptContent,
                            modTime,
                            cancellationToken);
                        await WriteTextFileToTar(
                            tarWriter,
                            $"{emptyScriptFileName}.meta",
                            UnityMeta.GetMetaForExtension(GetStableGuid(identity, emptyScriptFileName), ".cs")!,
                            modTime,
                            cancellationToken);
                    }

                    var packageFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach ((FrameworkSpecificGroup item, HashSet<RegistryTargetFramework> frameworks) in collectedItems)
                    {
                        string folderPrefix = $"{PackagingConstants.Folders.Lib}{Path.DirectorySeparatorChar}{frameworks.First().Name}{Path.DirectorySeparatorChar}";
                        var filesToWrite = new List<PlatformFile>();

                        // Get any available runtime library groups
                        List<(string file, UnityOs, UnityCpu?)> runtimeLibs = await RuntimeLibraries
                            .GetSupportedRuntimeLibsAsync(packageReader, item.TargetFramework, _logger)
                            .ToListAsync(cancellationToken);

                        // Mark-up the platforms of all runtime libraries
                        var runtimePlatforms = new HashSet<PlatformDefinition>();
                        foreach ((string file, UnityOs os, UnityCpu? cpu) in runtimeLibs)
                        {
                            // Reject resource dlls since Unity can't use them and we're not handling paths
                            if (file.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            PlatformDefinition? platformDef = platformDefs.Find(os, cpu);
                            if (platformDef == null)
                            {
                                if (_logger.IsEnabled(LogLevel.Information))
                                {
                                    _logger.LogInformation(
                                        "Failed to find a platform definition for: {OperatingSystem}, {Cpu}",
                                        os,
                                        cpu);
                                }
                                continue;
                            }

                            // We have a platform, add this file to the set of files to write
                            runtimePlatforms.Add(platformDef!);
                            filesToWrite.Add(new PlatformFile(file, platformDef!));
                        }

                        // Compute the set of platforms covered by the lib dlls
                        HashSet<PlatformDefinition> libPlatforms = platformDefs.GetRemainingPlatforms(runtimePlatforms);

                        // Add the lib files
                        foreach (PlatformDefinition libPlatform in libPlatforms)
                        {
                            foreach (string? file in item.Items)
                            {
                                // Reject resource dlls since Unity can't use them and we're not handling paths
                                if (file.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }

                                filesToWrite.Add(new PlatformFile(file, libPlatform));
                            }
                        }

                        // Write the files
                        foreach (PlatformFile file in filesToWrite)
                        {
                            // Get the destination path
                            string fileInUnityPackage = file.GetDestinationPath(folderPrefix);

                            // Collect the folders' metas
                            {
                                string? fullPath = Path.GetDirectoryName(fileInUnityPackage);
                                string[] folders;

                                if (!string.IsNullOrEmpty(fullPath))
                                {
                                    folders = fullPath.Split(Path.DirectorySeparatorChar);
                                }
                                else
                                {
                                    folders = [];
                                }

                                string folder = string.Empty;

                                foreach (string relative in folders)
                                {
                                    folder = Path.Combine(folder, relative);
                                    packageFolders.Add(folder);
                                }
                            }

                            string? meta;

                            string fileExtension = Path.GetExtension(fileInUnityPackage);
                            if (fileExtension == ".dll")
                            {
                                // If we have multiple .NETStandard supported or there is just netstandard2.1 or the package can
                                // only be used when it is not netstandard 2.1
                                // We will use the define coming from the configuration file
                                // Otherwise, it means that the assembly is compatible with whatever netstandard, and we can simply
                                // use NET_STANDARD
                                string[]? defineConstraints = hasMultiNetStandard
                                    || hasOnlyNetStandard21
                                    || isPackageNetStandard21Assembly ? frameworks.First(x => x.Framework == item.TargetFramework).DefineConstraints : [];

                                meta = UnityMeta.GetMetaForDll(
                                    GetStableGuid(identity, fileInUnityPackage),
                                    file.Platform,
                                    [],
                                    defineConstraints != null ? defineConstraints.Concat(packageEntry.DefineConstraints) : []);
                            }
                            else
                            {
                                meta = UnityMeta.GetMetaForExtension(GetStableGuid(identity, fileInUnityPackage), fileExtension);
                            }

                            if (meta == null)
                            {
                                continue;
                            }

                            memStream.Position = 0;
                            memStream.SetLength(0);

                            await using Stream stream = await packageReader.GetStreamAsync(file.SourcePath, cancellationToken);

                            await stream.CopyToAsync(memStream, cancellationToken);

                            // write content
                            await WriteBufferToTar(
                                tarWriter,
                                fileInUnityPackage,
                                memStream,
                                modTime,
                                cancellationToken);

                            // write meta file
                            await WriteTextFileToTar(
                                tarWriter,
                                $"{fileInUnityPackage}.meta",
                                meta,
                                modTime,
                                cancellationToken);
                        }
                    }

                    // Write the native libraries
                    foreach ((string file, string[] folders, UnityOs os, UnityCpu cpu) in nativeFiles)
                    {
                        PlatformDefinition? platformDef = platformDefs.Find(os, cpu);
                        if (platformDef == null)
                        {
                            if (_logger.IsEnabled(LogLevel.Information))
                            {
                                _logger.LogInformation(
                                    "Failed to find a platform definition for: {OperatingSystem}, {Cpu}",
                                    os,
                                    cpu);
                            }
                            continue;
                        }

                        string extension = Path.GetExtension(file).ToLowerInvariant();
                        Guid guid = GetStableGuid(identity, file);
                        string? meta = extension switch
                        {
                            ".dll" or ".so" or ".dylib" or ".a" => UnityMeta.GetMetaForDll(guid, platformDef!, [], []),
                            _ => UnityMeta.GetMetaForExtension(guid, extension)
                        };

                        if (meta == null)
                        {
                            if (_logger.IsEnabled(LogLevel.Information))
                            {
                                _logger.LogInformation(
                                    "Skipping file without meta: {File} ...",
                                    file);
                            }
                            continue;
                        }

                        memStream.SetLength(0);

                        await using Stream stream = await packageReader.GetStreamAsync(file, cancellationToken);

                        await stream.CopyToAsync(memStream, cancellationToken);

                        await WriteBufferToTar(
                            tarWriter,
                            file,
                            memStream,
                            modTime,
                            cancellationToken);

                        await WriteTextFileToTar(
                            tarWriter,
                            $"{file}.meta",
                            meta,
                            modTime,
                            cancellationToken);

                        // Remember all folders for meta files
                        string folder = string.Empty;

                        foreach (string relative in folders)
                        {
                            folder = Path.Combine(folder, relative);
                            packageFolders.Add(folder);
                        }
                    }

                    foreach (string folder in packageFolders)
                    {
                        await WriteTextFileToTar(
                            tarWriter,
                            $"{folder}.meta",
                            UnityMeta.GetMetaForFolder(GetStableGuid(identity, folder)),
                            modTime,
                            cancellationToken);
                    }

                    // Write the package,json
                    UnityPackage unityPackage = CreateUnityPackage(npmPackageInfo, npmPackageVersion);
                    string unityPackageAsJson = await unityPackage.ToJson(
                        UnityNuGetJsonSerializerContext.Default.UnityPackage,
                        cancellationToken);
                    const string packageJsonFileName = "package.json";

                    await WriteTextFileToTar(
                        tarWriter,
                        packageJsonFileName,
                        unityPackageAsJson,
                        modTime,
                        cancellationToken);
                    await WriteTextFileToTar(
                        tarWriter,
                        $"{packageJsonFileName}.meta",
                        UnityMeta.GetMetaForExtension(GetStableGuid(identity, packageJsonFileName), ".json")!,
                        modTime,
                        cancellationToken);

                    // Write the license to the package if any
                    await TryToWriteLicenseFiles(
                        packageMeta,
                        identity,
                        tarWriter,
                        modTime,
                        cancellationToken);
                }

                bool canSign = _canSignPackages && _unityPackageSigner.CanSign(identity.Id);
                bool reuseSignedPackage = false;
                string? unsignedSha256 = null;

                if (canSign)
                {
                    unsignedSha256 = Sha256sum(unsignedPackageFilePath);
                    reuseSignedPackage = IsSignedPackageReusable(identity, npmPackageVersion, unsignedSha256);
                }

                if (reuseSignedPackage)
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        // The unsigned content is identical to what was signed last time, so the
                        // existing signed tarball is still valid. Reusing it keeps the published
                        // checksum stable instead of producing a new signature.
                        _logger.LogInformation(
                            "Reusing signed Unity package `{UnityPackageFileName}`: unsigned content is unchanged",
                            unityPackageFileName);
                    }

                    File.Delete(unsignedPackageFilePath);
                }
                else if (canSign)
                {
                    string tempPackageDirectoryPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
                    string tempSignedDirectoryPath = Path.Combine(_rootPersistentFolder, $".signing-{Path.GetRandomFileName()}");

                    Directory.CreateDirectory(tempPackageDirectoryPath);
                    Directory.CreateDirectory(tempSignedDirectoryPath);

                    try
                    {
                        using (FileStream fileStream = File.OpenRead(unsignedPackageFilePath))
                        {
                            using (GZipStream gzipStream = new(fileStream, CompressionMode.Decompress))
                            {
                                TarFile.ExtractToDirectory(gzipStream, tempPackageDirectoryPath, overwriteFiles: true);
                            }
                        }

                        await _unityPackageSigner.Sign(Path.Combine(tempPackageDirectoryPath, "package"), tempSignedDirectoryPath, cancellationToken);

                        string signedPackageFilePath = Path.Combine(tempSignedDirectoryPath, unityPackageFileName);
                        var signedPackageFile = new FileInfo(signedPackageFilePath);

                        if (!signedPackageFile.Exists || signedPackageFile.Length == 0)
                        {
                            throw new InvalidOperationException($"The Unity package signer did not produce `{unityPackageFileName}`.");
                        }

                        File.Move(signedPackageFilePath, unityPackageFilePath, overwrite: true);
                        packageFileWritten = true;
                    }
                    finally
                    {
                        try
                        {
                            if (Directory.Exists(tempPackageDirectoryPath))
                            {
                                Directory.Delete(tempPackageDirectoryPath, recursive: true);
                            }

                            if (Directory.Exists(tempSignedDirectoryPath))
                            {
                                Directory.Delete(tempSignedDirectoryPath, recursive: true);
                            }
                        }
                        catch
                        {
                            // ignored
                        }
                    }

                    File.Delete(unsignedPackageFilePath);

                    if (unsignedSha256 is not null)
                    {
                        await WriteUnsignedPackageSha256(identity, npmPackageVersion, unsignedSha256, cancellationToken);
                    }
                }
                else
                {
                    File.Move(unsignedPackageFilePath, unityPackageFilePath, overwrite: true);
                    packageFileWritten = true;

                    string unsignedSha256Path = GetUnsignedPackageSha256Path(identity, npmPackageVersion);
                    if (File.Exists(unsignedSha256Path))
                    {
                        File.Delete(unsignedSha256Path);
                    }
                }

                await using (FileStream stream = File.OpenRead(unityPackageFilePath))
                {
                    string sha1 = Sha1sum(stream);

                    await WriteUnityPackageSha1(
                        identity,
                        npmPackageVersion,
                        sha1,
                        cancellationToken);

                    npmPackageVersion.Distribution.Shasum = sha1;
                }
            }
            catch (Exception ex)
            {
                try
                {
                    File.Delete(unsignedPackageFilePath);

                    if (packageFileWritten)
                    {
                        File.Delete(unityPackageFilePath);
                    }
                }
                catch
                {
                    // ignored
                }

                _logger.LogWarning(
                    ex,
                    "Error while processing package `{PackageIdentity}`",
                    identity);
            }
        }

        private async Task TryToWriteAnalyzerFiles(
            PackageReaderBase packageReader,
            PackageIdentity identity,
            TarWriter tarWriter,
            MemoryStream memStream,
            DateTimeOffset modTime,
            CancellationToken cancellationToken = default)
        {
            IDictionary<string, string> supportedFiles = await RoslynAnalyzersHelper.GetUnitySupportedFiles(
                packageReader,
                _roslynAnalyzerVersions,
                cancellationToken);

            List<string> createdDirectoryList = [];

            foreach (KeyValuePair<string, string> supportedFile in supportedFiles)
            {
                string filePath = supportedFile.Key;
                string meta = supportedFile.Value;

                string folderPrefix = Path.GetDirectoryName(filePath)!;

                // Write folder meta
                if (!string.IsNullOrEmpty(folderPrefix))
                {
                    StringBuilder directoryNameBuilder = new();

                    foreach (string directoryName in folderPrefix.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                    {
                        directoryNameBuilder.Append(directoryName);
                        directoryNameBuilder.Append(Path.DirectorySeparatorChar);

                        string processedDirectoryName = directoryNameBuilder.ToString()[0..^1];

                        if (createdDirectoryList.Any(d => d.Equals(processedDirectoryName)))
                        {
                            continue;
                        }

                        createdDirectoryList.Add(processedDirectoryName);

                        // write meta file for the folder
                        await WriteTextFileToTar(
                            tarWriter,
                            $"{processedDirectoryName}.meta",
                            UnityMeta.GetMetaForFolder(GetStableGuid(identity, processedDirectoryName)),
                            modTime,
                            cancellationToken);
                    }
                }

                string fileInUnityPackage = $"{folderPrefix}{Path.DirectorySeparatorChar}{Path.GetFileName(filePath)}";

                memStream.Position = 0;
                memStream.SetLength(0);

                await using Stream stream = await packageReader.GetStreamAsync(filePath, cancellationToken);

                await stream.CopyToAsync(memStream, cancellationToken);

                // write content
                await WriteBufferToTar(
                    tarWriter,
                    fileInUnityPackage,
                    memStream,
                    modTime,
                    cancellationToken);

                // write meta file
                await WriteTextFileToTar(
                    tarWriter,
                    $"{fileInUnityPackage}.meta",
                    meta,
                    modTime,
                    cancellationToken);
            }
        }

        private static async Task TryToWriteLicenseFiles(
            IPackageSearchMetadata packageMeta,
            PackageIdentity identity,
            TarWriter tarWriter,
            DateTime modTime,
            CancellationToken cancellationToken = default)
        {
            string? license = null;
            string? licenseUrlText = null;

            string? licenseUrl = packageMeta.LicenseMetadata?.LicenseUrl.ToString() ?? packageMeta.LicenseUrl?.ToString();

            if (!string.IsNullOrEmpty(licenseUrl))
            {
                try
                {
                    // Try to fetch the license from an URL
                    using (var httpClient = new HttpClient())
                    {
                        licenseUrlText = await httpClient.GetStringAsync(licenseUrl, cancellationToken);
                    }

                    // If the license text is HTML, try to remove all text
                    if (licenseUrlText != null)
                    {
                        licenseUrlText = licenseUrlText.Trim();

                        if (licenseUrlText.StartsWith('<'))
                        {
                            try
                            {
                                licenseUrlText = NUglify.Uglify.HtmlToText(licenseUrlText, HtmlToTextOptions.KeepStructure).Code ?? licenseUrlText;
                            }
                            catch
                            {
                                // ignored
                            }
                        }
                    }
                }
                catch
                {
                    // ignored
                }
            }

            if (!string.IsNullOrEmpty(packageMeta.LicenseMetadata?.License))
            {
                license = packageMeta.LicenseMetadata.License;
            }

            // If the license fetched from the URL is bigger, use that one to put into the file
            if (licenseUrlText != null && (license == null || licenseUrlText.Length > license.Length))
            {
                license = licenseUrlText;
            }

            if (!string.IsNullOrEmpty(license))
            {
                const string licenseMdFile = "License.md";

                await WriteTextFileToTar(
                    tarWriter,
                    licenseMdFile,
                    license,
                    modTime,
                    cancellationToken);

                await WriteTextFileToTar(
                    tarWriter,
                    $"{licenseMdFile}.meta",
                    UnityMeta.GetMetaForExtension(GetStableGuid(identity, licenseMdFile), ".md")!,
                    modTime,
                    cancellationToken);
            }
        }

        internal static Guid GetStableGuid(PackageIdentity identity, string name)
        {
            return StringToGuid($"{identity.Id}/{name}*");
        }

        private FileInfo GetUnityPackageFileInfo(PackageIdentity identity, NpmPackageVersion packageVersion)
        {
            return new FileInfo(GetUnityPackagePath(identity, packageVersion));
        }

        private string GetUnityPackageFileName(PackageIdentity identity, NpmPackageVersion packageVersion)
        {
            return $"{_unityScope}.{identity.Id.ToLowerInvariant()}-{packageVersion.Version}.tgz";
        }

        private string GetUnityPackageDescFileName(string packageName)
        {
            return $"{_unityScope}.{packageName}.json";
        }

        private string GetUnityPackageSha1FileName(PackageIdentity identity, NpmPackageVersion packageVersion)
        {
            return $"{_unityScope}.{identity.Id.ToLowerInvariant()}-{packageVersion.Version}.sha1";
        }

        internal void DeleteUnityPackage(PackageIdentity identity, NpmPackageVersion packageVersion)
        {
            var packageFile = new FileInfo(GetUnityPackagePath(identity, packageVersion));

            if (packageFile.Exists)
            {
                packageFile.Delete();
            }
            var sha1File = new FileInfo(GetUnityPackageSha1Path(identity, packageVersion));

            if (sha1File.Exists)
            {
                sha1File.Delete();
            }
            var unsignedSha256File = new FileInfo(GetUnsignedPackageSha256Path(identity, packageVersion));

            if (unsignedSha256File.Exists)
            {
                unsignedSha256File.Delete();
            }
        }

        /// <summary>
        /// A signed tarball can be reused when the unsigned tarball it was produced from
        /// has the same SHA-256 digest as the one just built. Signing is not deterministic
        /// (the attestation carries a fresh RFC 3161 timestamp), so re-signing identical
        /// content would change the published checksum for no reason.
        /// </summary>
        private bool IsSignedPackageReusable(PackageIdentity identity, NpmPackageVersion packageVersion, string unsignedSha256)
        {
            var unsignedSha256File = new FileInfo(GetUnsignedPackageSha256Path(identity, packageVersion));

            if (!unsignedSha256File.Exists || unsignedSha256File.Length == 0)
            {
                return false;
            }

            string recordedSha256 = File.ReadAllText(unsignedSha256File.FullName).Trim();

            return string.Equals(recordedSha256, unsignedSha256, StringComparison.OrdinalIgnoreCase)
                && IsUnityPackageValid(identity, packageVersion)
                && IsUnityPackageSha1Valid(identity, packageVersion);
        }

        private async Task WriteUnsignedPackageSha256(PackageIdentity identity, NpmPackageVersion packageVersion, string unsignedSha256, CancellationToken cancellationToken = default)
        {
            await File.WriteAllTextAsync(GetUnsignedPackageSha256Path(identity, packageVersion), unsignedSha256, cancellationToken);
        }

        private bool IsUnityPackageValid(PackageIdentity identity, NpmPackageVersion packageVersion)
        {
            var packageFile = new FileInfo(GetUnityPackagePath(identity, packageVersion));

            return packageFile.Exists && packageFile.Length > 0;
        }

        private bool IsUnityPackageSha1Valid(PackageIdentity identity, NpmPackageVersion packageVersion)
        {
            var sha1File = new FileInfo(GetUnityPackageSha1Path(identity, packageVersion));

            return sha1File.Exists && sha1File.Length > 0;
        }

        private async Task<string> ReadUnityPackageSha1(
            PackageIdentity identity,
            NpmPackageVersion packageVersion,
            CancellationToken cancellationToken = default)
        {
            return await File.ReadAllTextAsync(GetUnityPackageSha1Path(identity, packageVersion), cancellationToken);
        }

        private async Task WriteUnityPackageSha1(
            PackageIdentity identity,
            NpmPackageVersion packageVersion,
            string sha1,
            CancellationToken cancellationToken = default)
        {
            await File.WriteAllTextAsync(GetUnityPackageSha1Path(identity, packageVersion), sha1, cancellationToken);
        }

        private string GetUnityPackagePath(PackageIdentity identity, NpmPackageVersion packageVersion) => Path.Combine(_rootPersistentFolder, GetUnityPackageFileName(identity, packageVersion));

        private string GetUnsignedPackageSha256Path(PackageIdentity identity, NpmPackageVersion packageVersion) => $"{GetUnityPackagePath(identity, packageVersion)}.unsigned.sha256";

        private string GetUnityPackageSha1Path(PackageIdentity identity, NpmPackageVersion packageVersion) => Path.Combine(_rootPersistentFolder, GetUnityPackageSha1FileName(identity, packageVersion));

        private string GetUnityPackageDescPath(string packageName) => Path.Combine(_rootPersistentFolder, GetUnityPackageDescFileName(packageName));

        private bool TryReadPackageCacheEntry(string packageName, [NotNullWhen(true)] out NpmPackageCacheEntry? cacheEntry)
        {
            cacheEntry = null;

            string path = GetUnityPackageDescPath(packageName);

            if (!File.Exists(path)) return false;

            try
            {
                string cacheEntryAsJson = File.ReadAllText(path);
                cacheEntry = JsonSerializer.Deserialize(cacheEntryAsJson, UnityNuGetJsonSerializerContext.Default.NpmPackageCacheEntry);

                cacheEntry?.Json = cacheEntryAsJson;

                return cacheEntry != null;
            }
            catch
            {
                // ignore
            }

            return false;
        }

        private async Task WritePackageCacheEntry(
            string packageName,
            NpmPackageCacheEntry cacheEntry,
            CancellationToken cancellationToken = default)
        {
            string path = GetUnityPackageDescPath(packageName);
            string newJson = await cacheEntry.ToJson(UnityNuGetJsonSerializerContext.Default.NpmPackageCacheEntry, cancellationToken);

            // Only update if entry is different
            if (!string.Equals(newJson, cacheEntry.Json, StringComparison.InvariantCulture))
            {
                await File.WriteAllTextAsync(
                    path,
                    await cacheEntry.ToJson(UnityNuGetJsonSerializerContext.Default.NpmPackageCacheEntry, cancellationToken),
                    cancellationToken);
            }
        }

        private static async Task WriteTextFileToTar(TarWriter tarWriter, string filePath, string content, DateTimeOffset modTime, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tarWriter);
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(content);

            await using MemoryStream memoryStream = new(s_utf8EncodingNoBom.GetBytes(content));

            await WriteBufferToTar(tarWriter, filePath, memoryStream, modTime, cancellationToken);
        }

        private static async Task WriteBufferToTar(TarWriter tarWriter, string filePath, Stream stream, DateTimeOffset modTime, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(tarWriter);
            ArgumentNullException.ThrowIfNull(filePath);
            ArgumentNullException.ThrowIfNull(stream);

            filePath = filePath.Replace(@"\", "/");
            filePath = filePath.TrimStart('/');

            if (stream.CanSeek)
            {
                stream.Position = 0;
            }

            var tarEntry = new PaxTarEntry(TarEntryType.RegularFile, $"package/{filePath}")
            {
                ModificationTime = modTime,
                DataStream = stream
            };

            await tarWriter.WriteEntryAsync(tarEntry, cancellationToken);
        }

        private static UnityPackage CreateUnityPackage(NpmPackageInfo npmPackageInfo, NpmPackageVersion npmPackageVersion)
        {
            var unityPackage = new UnityPackage
            {
                Name = npmPackageInfo.Name,
                DisplayName = npmPackageVersion.DisplayName,
                Version = npmPackageVersion.Version,
                Description = npmPackageInfo.Description,
                Unity = npmPackageVersion.Unity
            };
            unityPackage.Dependencies.AddRange(npmPackageVersion.Dependencies);
            unityPackage.Keywords.AddRange(npmPackageInfo.Keywords);

            return unityPackage;
        }

        private static UnityAsmdef CreateAnalyzerAmsdef(PackageIdentity packageIdentity)
        {
            return new()
            {
                Name = $"{packageIdentity.Id}_Unity", // Add _Unity suffix because Unity has a validation so that assemblies names do not collide with asmdefs assembly names
                IncludePlatforms = ["Editor"]
            };
        }

        private static Guid StringToGuid(string text)
        {
            byte[] guid = new byte[16];
            byte[] inputBytes = Encoding.UTF8.GetBytes(text);
            byte[] hash = SHA1.HashData(inputBytes);

            Array.Copy(hash, 0, guid, 0, guid.Length);

            // Follow UUID for SHA1 based GUID
            const int version = 5; // SHA1 (3 for MD5)
            guid[6] = (byte)((guid[6] & 0x0F) | (version << 4));
            guid[8] = (byte)((guid[8] & 0x3F) | 0x80);

            return new Guid(guid);
        }

        private static string Sha256sum(string filePath)
        {
            using FileStream stream = File.OpenRead(filePath);

            byte[] hash = SHA256.HashData(stream);
            var sb = new StringBuilder(hash.Length * 2);

            foreach (byte b in hash)
            {
                sb.Append(b.ToString("x2"));
            }

            return sb.ToString();
        }

        private static string Sha1sum(Stream stream)
        {
            byte[] hash = SHA1.HashData(stream);
            var sb = new StringBuilder(hash.Length * 2);

            foreach (byte b in hash)
            {
                sb.Append(b.ToString("x2"));
            }

            return sb.ToString();
        }

        private static List<string> SplitCommaSeparatedString(string input)
        {
            var list = new List<string>();

            if (input == null)
            {
                return list;
            }

            char[] separators = [',', ';'];

            foreach (string entry in input.Split(separators, StringSplitOptions.RemoveEmptyEntries))
            {
                list.Add(entry.Trim());
            }

            return list;
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                _sourceCacheContext.Dispose();
            }
        }
    }
}
