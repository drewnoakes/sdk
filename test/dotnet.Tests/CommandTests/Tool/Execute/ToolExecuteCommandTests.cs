// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.DotNet.Cli.Commands.Tool.Execute;
using Microsoft.DotNet.Cli.NuGetPackageDownloader;
using Microsoft.DotNet.Cli.ToolPackage;
using Microsoft.DotNet.Cli.Utils;
using Microsoft.DotNet.Tools.Tests.ComponentMocks;
using Microsoft.Extensions.DependencyModel.Tests;
using Microsoft.Extensions.EnvironmentAbstractions;
using Moq;
using NuGet.Configuration;
using NuGet.Versioning;
using Parser = Microsoft.DotNet.Cli.Parser;

namespace Microsoft.DotNet.Tests.Commands.Tool;

[TestClass]
public class ToolExecuteCommandTests : SdkTest
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void CancellationDuringAcquisitionDoesNotRunTheFallback(bool wrapped)
    {
        Exception error = wrapped
            ? new ToolPackageException("Canceled tool acquisition.", new OperationCanceledException())
            : new OperationCanceledException();
        Mock<IToolPackageDownloader> downloader = new();
        downloader.Setup(d => d.GetNuGetVersionAsync(
            It.IsAny<PackageLocation>(), It.IsAny<PackageId>(), It.IsAny<VerbosityOptions>(),
            It.IsAny<VersionRange>(), It.IsAny<RestoreActionConfig>(), It.IsAny<CancellationToken>()))
            .Throws(error);
        var command = new ToolExecuteCommand(
            Parser.Parse(["dnx", "Microsoft.DotNet.BuildX", "--prerelease"]),
            toolPackageDownloader: downloader.Object);

        Action execute = () => command.Execute(
            TestContext.CancellationToken,
            _ => Assert.Fail("A canceled acquisition must not launch the tool."),
            _ => throw new AssertFailedException("A canceled acquisition must not run the fallback."));

        execute.Should().Throw<Exception>().Which.Should().BeSameAs(error);
    }

    [TestMethod]
    public async Task ExactCachedVersionsDoNotQueryFeeds()
    {
        IToolPackage cached = CreatePackage("1.0.0");
        var downloader = WithCachedPackage(cached);
        var command = CreateCommand(downloader.Object);

        var result = await command.AcquireToolAsync(new PackageId("probe"), VersionRange.Parse("[1.0.0]"),
            TestContext.CancellationToken);

        result.Should().BeSameAs(cached);
        downloader.Verify(d => d.GetNuGetVersionAsync(It.IsAny<PackageLocation>(), It.IsAny<PackageId>(),
            It.IsAny<VerbosityOptions>(), It.IsAny<VersionRange>(), It.IsAny<RestoreActionConfig>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestMethod]
    [DataRow("0.9.0")]
    [DataRow("1.0.0")]
    public async Task FeedResultsDoNotDowngradeOrReplaceTheCachedVersion(string availableVersion)
    {
        IToolPackage cached = CreatePackage("1.0.0");
        var downloader = WithCachedPackage(cached);
        downloader.Setup(d => d.GetNuGetVersionAsync(It.IsAny<PackageLocation>(), It.IsAny<PackageId>(),
            It.IsAny<VerbosityOptions>(), It.IsAny<VersionRange>(), It.IsAny<RestoreActionConfig>(),
            It.IsAny<CancellationToken>())).ReturnsAsync((NuGetVersion.Parse(availableVersion), new PackageSource("https://feed")));

        var result = await CreateCommand(downloader.Object).AcquireToolAsync(new PackageId("probe"), VersionRange.Parse("*"),
            TestContext.CancellationToken);

        result.Should().BeSameAs(cached);
    }

    [TestMethod]
    public async Task ANewerFeedVersionIsAcquiredUsingItsResolvedSource()
    {
        var downloader = WithCachedPackage(CreatePackage("1.0.0"));
        IToolPackage newer = CreatePackage("2.0.0");
        PackageSource source = new("https://selected-feed");
        downloader.Setup(d => d.GetNuGetVersionAsync(It.IsAny<PackageLocation>(), It.IsAny<PackageId>(),
            It.IsAny<VerbosityOptions>(), It.IsAny<VersionRange>(), It.IsAny<RestoreActionConfig>(),
            It.IsAny<CancellationToken>())).ReturnsAsync((newer.Version, source));
        downloader.Setup(d => d.InstallPackage(
            It.Is<PackageLocation>(l => l.PackageSourceOverrides.Single() == source), It.IsAny<PackageId>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<VerbosityOptions>(), It.Is<VersionRange>(r => r.MinVersion == newer.Version &&
                r.MaxVersion == newer.Version && r.IsMinInclusive && r.IsMaxInclusive),
            null, false, false, true, It.IsAny<RestoreActionConfig>())).Returns(newer).Verifiable();

        var result = await CreateCommand(downloader.Object).AcquireToolAsync(new PackageId("probe"), VersionRange.Parse("*"),
            TestContext.CancellationToken);

        result.Should().BeSameAs(newer);
        downloader.Verify();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NoCacheAndColdAcquisitionUseAnUnboundedVersionLookup(bool noCache)
    {
        var downloader = WithCachedPackage(CreatePackage("1.0.0"), found: noCache);
        using CancellationTokenSource cancellation = new();
        downloader.Setup(d => d.GetNuGetVersionAsync(It.IsAny<PackageLocation>(), It.IsAny<PackageId>(),
            It.IsAny<VerbosityOptions>(), It.IsAny<VersionRange>(), It.IsAny<RestoreActionConfig>(), cancellation.Token))
            .Throws(new HttpRequestException("Feed unavailable."));
        var command = CreateCommand(downloader.Object, noCache);

        Func<Task> acquire = () => command.AcquireToolAsync(new PackageId("probe"), VersionRange.Parse("*"), cancellation.Token);

        await acquire.Should().ThrowAsync<HttpRequestException>();
        downloader.Verify(d => d.GetNuGetVersionAsync(It.IsAny<PackageLocation>(), It.IsAny<PackageId>(),
            It.IsAny<VerbosityOptions>(), It.IsAny<VersionRange>(), It.IsAny<RestoreActionConfig>(),
            cancellation.Token), Times.Once);
        if (noCache)
        {
            downloader.Verify(d => d.TryGetBestDownloadedTool(It.IsAny<PackageId>(), It.IsAny<VersionRange>(),
                It.IsAny<string>(), It.IsAny<VerbosityOptions>(), out It.Ref<IToolPackage?>.IsAny), Times.Never);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnOfflineFeedKeepsTheCachedToolButConfigurationErrorsDoNot(bool configurationError)
    {
        IToolPackage cached = CreatePackage("1.0.0");
        var downloader = WithCachedPackage(cached);
        Exception error = configurationError
            ? new NuGetPackageInstallerException("Invalid package source mapping.")
            : new HttpRequestException("Feed unavailable.");
        downloader.Setup(d => d.GetNuGetVersionAsync(It.IsAny<PackageLocation>(), It.IsAny<PackageId>(),
            It.IsAny<VerbosityOptions>(), It.IsAny<VersionRange>(), It.IsAny<RestoreActionConfig>(),
            It.IsAny<CancellationToken>())).Throws(error);
        var command = CreateCommand(downloader.Object);

        if (configurationError)
        {
            Func<Task> acquire = () => command.AcquireToolAsync(new PackageId("probe"), VersionRange.Parse("*"),
                TestContext.CancellationToken);
            (await acquire.Should().ThrowAsync<NuGetPackageInstallerException>()).Which.Should().BeSameAs(error);
        }
        else
        {
            (await command.AcquireToolAsync(new PackageId("probe"), VersionRange.Parse("*"),
                TestContext.CancellationToken)).Should().BeSameAs(cached);
        }
    }

    [TestMethod]
    public async Task FeedProbeTimeoutCancelsTheOutstandingRequest()
    {
        Mock<IToolPackageDownloader> downloader = new();
        bool requestCanceled = false;
        downloader.Setup(d => d.GetNuGetVersionAsync(It.IsAny<PackageLocation>(), It.IsAny<PackageId>(),
            It.IsAny<VerbosityOptions>(), It.IsAny<VersionRange>(), It.IsAny<RestoreActionConfig>(),
            It.IsAny<CancellationToken>())).Returns(async (PackageLocation _, PackageId _, VerbosityOptions _,
                VersionRange _, RestoreActionConfig _, CancellationToken token) =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException)
                {
                    requestCanceled = true;
                    throw;
                }
                return (NuGetVersion.Parse("2.0.0"), new PackageSource("https://feed"));
            });
        Stopwatch timer = Stopwatch.StartNew();

        var result = await ToolExecuteCommand.ProbeFeedsForBestVersionAsync(downloader.Object, new PackageLocation(),
            new PackageId("probe"), VersionRange.Parse("*"), NuGetVersion.Parse("1.0.0"),
            VerbosityOptions.quiet, new RestoreActionConfig(), CancellationToken.None);

        result.version.Should().Be(NuGetVersion.Parse("1.0.0"));
        result.source.Should().BeNull();
        requestCanceled.Should().BeTrue();
        timer.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CallerCancellationDuringTheProbeDoesNotRunCachedOrStockCommands(bool wrapped)
    {
        using CancellationTokenSource cancellation = new();
        var downloader = WithCachedPackage(CreatePackage("1.0.0"));
        downloader.Setup(d => d.GetNuGetVersionAsync(It.IsAny<PackageLocation>(), It.IsAny<PackageId>(),
            It.IsAny<VerbosityOptions>(), It.IsAny<VersionRange>(), It.IsAny<RestoreActionConfig>(),
            It.IsAny<CancellationToken>())).Returns(async (PackageLocation _, PackageId _, VerbosityOptions _,
                VersionRange _, RestoreActionConfig _, CancellationToken token) =>
            {
                cancellation.Cancel();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException) when (wrapped)
                {
                    throw new NuGetPackageInstallerException("Acquisition canceled.", new OperationCanceledException());
                }
                return (NuGetVersion.Parse("2.0.0"), new PackageSource("https://feed"));
            });
        var command = CreateCommand(downloader.Object);
        Task<int> execution = command.ExecuteAsync(
            cancellation.Token,
            _ => Assert.Fail("Canceled acquisition must not launch a tool."),
            _ => throw new AssertFailedException("Canceled acquisition must not fall back."));
        Func<Task> execute = () => execution;
        var error = (await execute.Should().ThrowAsync<Exception>()).Which;
        if (wrapped)
        {
            error.Should().BeOfType<NuGetPackageInstallerException>();
        }
        else
        {
            error.Should().BeAssignableTo<OperationCanceledException>();
        }
    }

    [TestMethod]
    [ResourceLock(WellKnownResources.EnvironmentVariables)]
    public async Task TheRealNuGetFeedRequestIsCanceledWithinTheProbeBudget()
    {
        await using StalledFeed feed = new();
        string directory = TestAssetsManager.CreateTestDirectory().Path;
        string config = Path.Combine(directory, "NuGet.Config");
        File.WriteAllText(config, $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="slow" value="{feed.Address}" allowInsecureConnections="true" />
              </packageSources>
            </configuration>
            """);
        var store = ToolPackageFactory.CreateConcreteToolPackageStore(new DirectoryPath(Path.Combine(directory, "store")));
        var downloader = new ToolPackageDownloader(store, currentWorkingDirectory: directory);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        string? previousTimeout = Environment.GetEnvironmentVariable(ToolExecuteCommand.FeedTimeoutEnvironmentVariableName);
        Environment.SetEnvironmentVariable(ToolExecuteCommand.FeedTimeoutEnvironmentVariableName, "500");
        Stopwatch timer = Stopwatch.StartNew();
        (NuGetVersion? version, PackageSource? source) result;
        try
        {
            result = await ToolExecuteCommand.ProbeFeedsForBestVersionAsync(downloader,
                new PackageLocation(nugetConfig: new FilePath(config)), new PackageId("probe"), VersionRange.Parse("*"),
                NuGetVersion.Parse("1.0.0"), VerbosityOptions.quiet, new RestoreActionConfig(),
                deadline.Token);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ToolExecuteCommand.FeedTimeoutEnvironmentVariableName, previousTimeout);
        }

        result.version.Should().Be(NuGetVersion.Parse("1.0.0"));
        result.source.Should().BeNull();
        feed.RequestReceived.Task.IsCompleted.Should().BeTrue("the test must reach a real HTTP request");
        timer.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    [DataRow("*", "2.0.0")]
    [DataRow("*-*", "3.0.0-preview")]
    [DataRow("[1.0.0]", "1.0.0")]
    [DataRow("[1.0.0,2.0.0)", "1.0.0")]
    [DataRow("[4.0.0]", null)]
    public void CachedVersionsRespectNuGetStablePrereleaseAndRangeRules(string range, string? expected)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: range).Path;
        var fileSystem = new FileSystemMockBuilder().UseCurrentSystemTemporaryDirectory().Build();
        var store = new ToolPackageStoreMock(new DirectoryPath(Path.Combine(directory, "store")), fileSystem);
        var downloader = new ToolPackageDownloaderMock2(store, "unused-runtime-graph", directory, fileSystem);
        PackageId id = new("cached-range-probe");
        foreach (string version in new[] { "1.0.0", "2.0.0", "3.0.0-preview" })
        {
            downloader.AddMockPackage(new MockFeedPackage
            {
                PackageId = id.ToString(),
                Version = version,
                ToolCommandName = "probe",
            });
        }
        foreach (string version in new[] { "1.0.0", "2.0.0", "3.0.0-preview" })
        {
            downloader.InstallPackage(new PackageLocation(), id, TestContext.CancellationToken,
                versionRange: VersionRange.Parse("[" + version + "]"));
        }

        bool found = downloader.TryGetBestDownloadedTool(id, VersionRange.Parse(range), null,
            VerbosityOptions.quiet, out IToolPackage? package);

        found.Should().Be(expected is not null);
        package?.Version.ToNormalizedString().Should().Be(expected);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TheRedistRunsCachedToolsOfflineAndNoCacheStillRequiresTheFeed(bool exactVersion)
    {
        const string packageId = "CacheFirstProbe";
        TestProject project = new(packageId)
        {
            TargetFrameworks = ToolsetInfo.CurrentTargetFramework,
            IsExe = true,
        };
        project.AdditionalProperties["PackAsTool"] = "true";
        project.AdditionalProperties["Version"] = "1.0.0";
        project.SourceFiles["Program.cs"] = """System.Console.WriteLine("cached-tool");""";
        var asset = TestAssetsManager.CreateTestProject(project, identifier: exactVersion.ToString());
        string feed = Directory.CreateDirectory(Path.Combine(asset.Path, "feed")).FullName;
        new DotnetPackCommand(Log).WithWorkingDirectory(Path.Combine(asset.Path, packageId))
            .WithEnvironmentVariable("DOTNET_AGENT_MODE", "off").Execute("-o", feed).Should().Pass();
        string cache = Path.Combine(asset.Path, "packages");

        CommandResult Run(params string[] args) => new DotnetCommand(Log, args)
            .WithWorkingDirectory(asset.Path)
            .WithEnvironmentVariable("DOTNET_AGENT_MODE", "off")
            .WithEnvironmentVariable("NUGET_PACKAGES", cache)
            .Execute();

        Run("dnx", packageId + "@1.0.0", "--source", feed).Should().Pass()
            .And.HaveStdOutContaining("cached-tool");
        string emptyFeed = Directory.CreateDirectory(Path.Combine(asset.Path, "offline-feed")).FullName;
        Directory.CreateDirectory(Path.Combine(cache, packageId.ToLowerInvariant(), "99.0.0"));
        string requested = exactVersion ? packageId + "@1.0.0" : packageId;

        Run("dnx", requested, "--source", emptyFeed).Should().Pass()
            .And.HaveStdOutContaining("cached-tool");
        Run("dnx", requested, "--source", emptyFeed, "--no-cache").Should().Fail()
            .And.NotHaveStdOutContaining("cached-tool");
        Run("dnx", packageId + "@2.0.0", "--source", emptyFeed).Should().Fail()
            .And.NotHaveStdOutContaining("cached-tool");
        File.WriteAllText(Path.Combine(asset.Path, packageId, "Program.cs"),
            """System.Console.WriteLine("updated-tool");""");
        new DotnetPackCommand(Log).WithWorkingDirectory(Path.Combine(asset.Path, packageId))
            .WithEnvironmentVariable("DOTNET_AGENT_MODE", "off")
            .Execute("-o", feed, "-p:Version=2.0.0").Should().Pass();
        Run("dnx", packageId, "--source", feed).Should().Pass()
            .And.HaveStdOutContaining("updated-tool");
    }

    private sealed class StalledFeed : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Task _serve;

        public StalledFeed()
        {
            _listener.Start();
            Address = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/index.json";
            _serve = ServeAsync();
        }

        public string Address { get; }
        public TaskCompletionSource RequestReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task ServeAsync()
        {
            try
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(_shutdown.Token);
                byte[] request = new byte[4096];
                if (await client.GetStream().ReadAsync(request, _shutdown.Token) > 0)
                {
                    RequestReceived.SetResult();
                    await Task.Delay(Timeout.Infinite, _shutdown.Token);
                }
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _shutdown.CancelAsync();
            await _serve;
            _listener.Stop();
            _shutdown.Dispose();
        }
    }

    private static IToolPackage CreatePackage(string version)
        => Mock.Of<IToolPackage>(p => p.Version == NuGetVersion.Parse(version));

    private static Mock<IToolPackageDownloader> WithCachedPackage(IToolPackage package, bool found = true)
    {
        IToolPackage? cached = found ? package : null;
        Mock<IToolPackageDownloader> downloader = new();
        downloader.Setup(d => d.TryGetBestDownloadedTool(It.IsAny<PackageId>(), It.IsAny<VersionRange>(),
            It.IsAny<string>(), It.IsAny<VerbosityOptions>(), out cached)).Returns(found);
        return downloader;
    }

    private static ToolExecuteCommand CreateCommand(IToolPackageDownloader downloader, bool noCache = false)
        => new(Parser.Parse(noCache ? ["dnx", "probe", "--prerelease", "--no-cache"]
                : ["dnx", "probe", "--prerelease"]),
            toolPackageDownloader: downloader);
}
