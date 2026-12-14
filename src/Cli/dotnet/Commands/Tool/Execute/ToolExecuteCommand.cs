// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using Microsoft.DotNet.Cli.CommandFactory;
using Microsoft.DotNet.Cli.CommandFactory.CommandResolution;
using Microsoft.DotNet.Cli.Commands.Tool.Install;
using Microsoft.DotNet.Cli.Commands.Tool.Restore;
using Microsoft.DotNet.Cli.Commands.Tool.Run;
using Microsoft.DotNet.Cli.Extensions;
using Microsoft.DotNet.Cli.NuGetPackageDownloader;
using Microsoft.DotNet.Cli.ToolManifest;
using Microsoft.DotNet.Cli.ToolPackage;
using Microsoft.DotNet.Cli.Utils;
using Microsoft.DotNet.Cli.Utils.Extensions;
using Microsoft.Extensions.EnvironmentAbstractions;
using NuGet.Configuration;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;

namespace Microsoft.DotNet.Cli.Commands.Tool.Execute;

internal sealed class ToolExecuteCommand : CommandBase<ToolExecuteCommandDefinitionBase>
{
    internal const int DefaultFeedTimeoutMilliseconds = 100;
    internal const string FeedTimeoutEnvironmentVariableName = "DNX_FEED_TIMEOUT_MILLISECONDS";

    private readonly PackageIdentityWithRange _packageToolIdentityArgument;
    private readonly IEnumerable<string> _forwardArguments;
    private readonly bool _allowRollForward;
    private readonly string? _configFile;
    private readonly string[] _sources;
    private readonly string[] _addSource;
    private readonly VerbosityOptions _verbosity;
    private readonly IToolPackageDownloader _toolPackageDownloader;

    private readonly RestoreActionConfig _restoreActionConfig;

    private readonly ToolManifestFinder _toolManifestFinder;

    public ToolExecuteCommand(ParseResult result, ToolManifestFinder? toolManifestFinder = null,
        string? currentWorkingDirectory = null, IToolPackageDownloader? toolPackageDownloader = null)
        : base(result)
    {
        _packageToolIdentityArgument = result.GetValue(Definition.PackageIdentityArgument);
        _forwardArguments = result.GetValue(Definition.CommandArgument) ?? [];
        _allowRollForward = result.GetValue(Definition.RollForwardOption);
        _configFile = result.GetValue(Definition.ConfigOption)?.FullName;
        _sources = result.GetValue(Definition.SourceOption) ?? [];
        _addSource = result.GetValue(Definition.AddSourceOption) ?? [];
        _verbosity = result.GetValue(Definition.VerbosityOption);
        _restoreActionConfig = Definition.RestoreOptions.ToRestoreActionConfig(result);
        _toolPackageDownloader = toolPackageDownloader ?? ToolPackageFactory.CreateToolPackageStoresAndDownloader().downloader;
        _toolManifestFinder = toolManifestFinder ?? new ToolManifestFinder(new DirectoryPath(currentWorkingDirectory ?? Directory.GetCurrentDirectory()));
    }

    public override int Execute(CancellationToken cancellationToken) => ExecuteAsync(cancellationToken).GetAwaiter().GetResult();

    internal int Execute(CancellationToken cancellationToken, Action<Utils.Command>? configureCommand,
        Func<Exception, int>? acquisitionFailureHandler = null)
        => ExecuteAsync(cancellationToken, configureCommand, acquisitionFailureHandler).GetAwaiter().GetResult();

    internal async Task<int> ExecuteAsync(CancellationToken cancellationToken, Action<Utils.Command>? configureCommand = null,
        Func<Exception, int>? acquisitionFailureHandler = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var versionRange = VersionRangeUtilities.GetVersionRange(
            _packageToolIdentityArgument.VersionRange?.OriginalString,
            _parseResult.GetValue(Definition.VersionOption),
            _parseResult.GetValue(Definition.PrereleaseOption));

        PackageId packageId = new PackageId(_packageToolIdentityArgument.Id);

        using var toolLocationActivity = Activities.Source.StartActivity("find-tool");
        toolLocationActivity?.SetTag("tool.package.id", packageId.ToString());
        toolLocationActivity?.SetTag("tool.package.version", versionRange?.ToString() ?? "latest");

        //  Look in local tools manifest first, but only if version is not specified
        if (versionRange == null)
        {
            var localToolsResolverCache = new LocalToolsResolverCache();

            if (_toolManifestFinder.TryFindPackageId(packageId, out var toolManifestPackage))
            {
                toolLocationActivity?.SetTag("tool.exec.kind", "local");
                toolLocationActivity?.Stop();

                var toolPackageRestorer = new ToolPackageRestorer(
                    _toolPackageDownloader,
                    _sources,
                    overrideSources: [],
                    _verbosity,
                    _restoreActionConfig,
                    localToolsResolverCache,
                    new FileSystemWrapper());

                var restoreResult = await toolPackageRestorer.InstallPackageAsync(
                    toolManifestPackage,
                    _configFile == null ? null : new FilePath(_configFile),
                    cancellationToken);

                if (!restoreResult.IsSuccess)
                {
                    Reporter.Error.WriteLine(restoreResult.Message.Red());
                    return 1;
                }

                if (restoreResult.SaveToCache is not null)
                {
                    localToolsResolverCache.Save(new Dictionary<RestoredCommandIdentifier, ToolCommand>
                    {
                        { restoreResult.SaveToCache.Value.restoredCommandIdentifier, restoreResult.SaveToCache.Value.toolCommand }
                    });
                }

                var localToolsCommandResolver = new LocalToolsCommandResolver(
                    _toolManifestFinder,
                    localToolsResolverCache);

                return ToolRunCommand.ExecuteCommand(
                    localToolsCommandResolver,
                    toolManifestPackage.CommandNames.Single().Value,
                    _forwardArguments,
                    _allowRollForward,
                    cancellationToken,
                    configureCommand);
            }
        }

        IToolPackage toolPackage;
        try
        {
            toolPackage = await AcquireToolAsync(packageId, versionRange, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (acquisitionFailureHandler is not null &&
            !cancellationToken.IsCancellationRequested && IsAcquisitionFailure(error))
        {
            toolLocationActivity?.Stop();
            return acquisitionFailureHandler(error);
        }

        cancellationToken.ThrowIfCancellationRequested();
        toolLocationActivity?.SetTag("tool.exec.kind", "one-shot");
        toolLocationActivity?.Stop();
        using var toolExecuteActivity = Activities.Source.StartActivity("execute-tool");
        toolExecuteActivity?.SetTag("tool.package.id", packageId.ToString());
        toolExecuteActivity?.SetTag("tool.package.version", toolPackage.Version.ToString());
        toolExecuteActivity?.SetTag("tool.runner", toolPackage.Command.Runner);
        var commandSpec = ToolCommandSpecCreator.CreateToolCommandSpec(toolPackage.Command.Name.Value, toolPackage.Command.Executable.Value, toolPackage.Command.Runner, _allowRollForward, _forwardArguments);
        var command = CommandFactoryUsingResolver.Create(commandSpec);
        configureCommand?.Invoke(command);
        return command.Execute(cancellationToken).ExitCode;
    }

    internal async Task<IToolPackage> AcquireToolAsync(
        PackageId packageId, VersionRange? versionRange, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var packageLocation = new PackageLocation(
                nugetConfig: _configFile != null ? new(_configFile) : null,
                sourceFeedOverrides: _sources,
                additionalFeeds: _addSource);

        VersionRange effectiveVersionRange = versionRange ?? VersionRange.Parse("*");
        (NuGetVersion version, PackageSource source) resolved;
        if (!_restoreActionConfig.NoCache && _toolPackageDownloader.TryGetBestDownloadedTool(
            packageId, effectiveVersionRange, targetFramework: null, _verbosity, out IToolPackage? cachedTool))
        {
            if (IsExactVersion(effectiveVersionRange))
            {
                return cachedTool;
            }

            var available = await ProbeFeedsForBestVersionAsync(
                _toolPackageDownloader, packageLocation, packageId, effectiveVersionRange,
                cachedTool.Version, _verbosity, _restoreActionConfig, cancellationToken,
                GetFeedTimeoutMilliseconds()).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (available is not { } found || found.version <= cachedTool.Version)
            {
                return cachedTool;
            }
            resolved = found;
        }
        else
        {
            resolved = await _toolPackageDownloader.GetNuGetVersionAsync(
                packageLocation, packageId, _verbosity, effectiveVersionRange,
                _restoreActionConfig, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var (bestVersion, packageSource) = resolved;

        //  TargetFramework is null, which means to use the current framework.  Global tools can override the target framework to use (or select assets for),
        //  but we don't support this for local or one-shot tools.
        if (!_toolPackageDownloader.TryGetDownloadedTool(packageId, bestVersion, targetFramework: null, verbosity: _verbosity,
            out IToolPackage? toolPackage))
        {
            //  We've already determined which source we will use and will use it to download the package.
            //  So set the package location here to override the source feeds to just the source we already resolved to.
            //  This does mean that we won't work with feeds that have a primary package but where the RID-specific packages are on
            //  other feeds, but this is probably OK.
            var downloadPackageLocation = new PackageLocation(
                nugetConfig: _configFile != null ? new(_configFile) : null,
                sourceFeedOverrides: _sources,
                additionalFeeds: _addSource,
                packageSourceOverrides: [packageSource]);

            toolPackage = _toolPackageDownloader.InstallPackage(
                downloadPackageLocation,
                packageId: packageId,
                cancellationToken: cancellationToken,
                verbosity: _verbosity,
                versionRange: new VersionRange(bestVersion, true, bestVersion, true),
                isGlobalToolRollForward: false,
                restoreActionConfig: _restoreActionConfig);
        }

        return toolPackage;
    }

    internal static async Task<(NuGetVersion version, PackageSource source)?> ProbeFeedsForBestVersionAsync(
        IToolPackageDownloader downloader, PackageLocation packageLocation, PackageId packageId,
        VersionRange versionRange, NuGetVersion cachedVersion, VerbosityOptions verbosity,
        RestoreActionConfig restoreActionConfig, CancellationToken cancellationToken,
        int timeoutMilliseconds = DefaultFeedTimeoutMilliseconds)
    {
        using var timeout = new CancellationTokenSource(timeoutMilliseconds);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var result = await downloader.GetNuGetVersionAsync(
                packageLocation, packageId, verbosity, versionRange, restoreActionConfig, linked.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception error) when (timeout.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested && ContainsCancellation(error))
        {
            Reporter.Verbose.WriteLine(string.Format(CliCommandStrings.ToolExecuteCachedToolFeedProbeTimedOut,
                packageId, cachedVersion, timeoutMilliseconds));
            return null;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            !ContainsCancellation(error) && IsFeedProbeFailure(error))
        {
            Reporter.Verbose.WriteLine(string.Format(CliCommandStrings.ToolExecuteCachedToolFeedProbeFailed,
                packageId, cachedVersion, error.Message.Split('\n', 2)[0].Trim()));
            return null;
        }
    }

    internal static int GetFeedTimeoutMilliseconds()
        => int.TryParse(Environment.GetEnvironmentVariable(FeedTimeoutEnvironmentVariableName), out int timeout) && timeout > 0
            ? timeout : DefaultFeedTimeoutMilliseconds;

    private static bool IsExactVersion(VersionRange range)
        => range.HasLowerAndUpperBounds && range.IsMinInclusive && range.IsMaxInclusive &&
            range.MinVersion == range.MaxVersion;

    private static bool ContainsCancellation(Exception error)
        => error is OperationCanceledException || error.InnerException is not null && ContainsCancellation(error.InnerException);

    private static bool IsFeedProbeFailure(Exception error)
        => error is NuGetPackageNotFoundException or FatalProtocolException or HttpRequestException ||
            error.InnerException is not null && IsFeedProbeFailure(error.InnerException);

    private static bool IsAcquisitionFailure(Exception error)
    {
        bool acquisitionFailure = false;
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException)
            {
                return false;
            }
            acquisitionFailure |= current is NuGetPackageInstallerException or ToolPackageException
                or FatalProtocolException or HttpRequestException;
        }
        return acquisitionFailure;
    }

}
