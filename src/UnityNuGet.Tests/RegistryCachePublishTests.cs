using System;
using NUnit.Framework;
using UnityNuGet.Npm;

namespace UnityNuGet.Tests
{
    public class RegistryCachePublishTests
    {
        [Test]
        public void RemoveVersionWithoutPackage_DropsVersionAndRetargetsLatest()
        {
            NpmPackage npmPackage = new();
            NpmPackageInfo npmPackageInfo = new();

            npmPackage.DistTags["latest"] = "2.0.0";
            npmPackageInfo.Versions["2.0.0"] = "latest";

            foreach (string version in new[] { "1.0.0", "2.0.0" })
            {
                npmPackage.Versions[version] = new NpmPackageVersion { Version = version, Name = "org.nuget.example" };
                npmPackage.Time[version] = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                npmPackageInfo.Versions[version] = "latest";
            }

            RegistryCache.RemoveVersionWithoutPackage(npmPackage, npmPackageInfo, "2.0.0");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(npmPackage.Versions.Keys, Is.EquivalentTo(new[] { "1.0.0" }));
                Assert.That(npmPackage.Time.ContainsKey("2.0.0"), Is.False);
                Assert.That(npmPackageInfo.Versions.ContainsKey("2.0.0"), Is.False);
                Assert.That(npmPackage.DistTags["latest"], Is.EqualTo("1.0.0"));
            }
        }

        [Test]
        public void RemoveVersionWithoutPackage_RemovesLatestWhenNoVersionRemains()
        {
            NpmPackage npmPackage = new();
            NpmPackageInfo npmPackageInfo = new();

            npmPackage.DistTags["latest"] = "1.0.0";
            npmPackage.Versions["1.0.0"] = new NpmPackageVersion { Version = "1.0.0", Name = "org.nuget.example" };
            npmPackageInfo.Versions["1.0.0"] = "latest";

            RegistryCache.RemoveVersionWithoutPackage(npmPackage, npmPackageInfo, "1.0.0");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(npmPackage.Versions, Is.Empty);
                Assert.That(npmPackage.DistTags.ContainsKey("latest"), Is.False);
            }
        }
    }
}
