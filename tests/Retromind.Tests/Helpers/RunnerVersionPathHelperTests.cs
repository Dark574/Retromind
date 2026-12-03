using Retromind.Helpers;
using Retromind.Models;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Helpers;

public sealed class RunnerVersionPathHelperTests
{
    [Fact]
    public void ResolveExecutablePath_AcceptsCompleteProtonDirectory()
    {
        using var temp = new TemporaryDirectory();
        var runnerDirectory = ProtonRunnerFixture.Create(temp, "GE-Proton");
        var protonExecutable = Path.Combine(runnerDirectory, "proton");

        var resolved = RunnerVersionPathHelper.ResolveExecutablePath(
            RunnerVersionKind.Proton,
            runnerDirectory);

        Assert.Equal(protonExecutable, resolved);
    }

    [Theory]
    [InlineData(""" "manifest" { "version" "2" "commandline" "/proton %verb%" } """, true)]
    [InlineData("manifest { version 2 // detail\n commandline \"/proton\t%verb%\" }", true)]
    [InlineData(""" "manifest" { "version" "2" "VERSION" "3" "commandline" "/proton %verb%" } """, false)]
    [InlineData(""" "manifest" { "version" "2" "commandline" "/proton %verb%" "commandline" "other" } """, false)]
    [InlineData(""" "manifest" { "version" "2" "commandline" "/proton %wrong%" } """, false)]
    [InlineData(""" "manifest" { "version" "2" "commandline" "/proton %verb%" """, false)]
    [InlineData(""" "other" { "version" "2" "commandline" "/proton %verb%" } """, false)]
    public void ResolveExecutablePath_ParsesAnUnambiguousManifestRegardlessOfLineBreaks(string manifest, bool accepted)
    {
        using var temp = new TemporaryDirectory();
        var runner = ProtonRunnerFixture.Create(temp, "GE-Proton");
        File.WriteAllText(Path.Combine(runner, "toolmanifest.vdf"), manifest);
        var result = RunnerVersionPathHelper.ResolveExecutablePath(RunnerVersionKind.Proton, runner);
        Assert.Equal(accepted ? Path.Combine(runner, "proton") : null, result);
    }

    [Fact]
    public void ResolveExecutablePath_RejectsNonExecutableOrMissingRuntimeWithValidManifest()
    {
        using var temp = new TemporaryDirectory();
        var runner = ProtonRunnerFixture.Create(temp, "GE-Proton");
        var entry = Path.Combine(runner, "proton");
        File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Null(RunnerVersionPathHelper.ResolveExecutablePath(RunnerVersionKind.Proton, runner));
        File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.Delete(Path.Combine(runner, "files", "bin", "wineserver"));
        Assert.Null(RunnerVersionPathHelper.ResolveExecutablePath(RunnerVersionKind.Proton, runner));
    }

    [Fact]
    public void ResolveExecutablePath_RejectsRemovedProtonDirectory()
    {
        using var temp = new TemporaryDirectory();
        var removedRunnerDirectory = temp.GetPath("GE-Proton-removed");

        var resolved = RunnerVersionPathHelper.ResolveExecutablePath(
            RunnerVersionKind.Proton,
            removedRunnerDirectory);

        Assert.Null(resolved);
    }

    [Theory]
    [InlineData("proton")]
    [InlineData("toolmanifest.vdf")]
    public void ResolveExecutablePath_RejectsIncompleteProtonDirectory(string onlyFile)
    {
        using var temp = new TemporaryDirectory();
        var runnerDirectory = temp.CreateDirectory("GE-Proton-incomplete");
        temp.CreateFile(Path.Combine("GE-Proton-incomplete", onlyFile));

        var resolved = RunnerVersionPathHelper.ResolveExecutablePath(
            RunnerVersionKind.Proton,
            runnerDirectory);

        Assert.Null(resolved);
    }

    [Fact]
    public void ResolveExecutablePath_AcceptsWineDirectory()
    {
        using var temp = new TemporaryDirectory();
        var runnerDirectory = temp.CreateDirectory("Wine");
        var wineExecutable = temp.CreateFile(Path.Combine("Wine", "bin", "wine"));

        var resolved = RunnerVersionPathHelper.ResolveExecutablePath(
            RunnerVersionKind.Wine,
            runnerDirectory);

        Assert.Equal(wineExecutable, resolved);
    }

    [Fact]
    public void ResolveConfiguredPath_RejectsRelativePathOutsideDataRoot()
    {
        var resolved = RunnerVersionPathHelper.ResolveConfiguredPath("../GE-Proton");

        Assert.Null(resolved);
    }
}
