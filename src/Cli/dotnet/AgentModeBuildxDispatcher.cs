// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics;
using Microsoft.DotNet.Cli.Extensions;
using Microsoft.DotNet.Cli.Commands;
using Microsoft.DotNet.Cli.Commands.Test;
using Microsoft.DotNet.Cli.Commands.Tool.Execute;
using Microsoft.DotNet.Cli.Telemetry;
using Microsoft.DotNet.Cli.Utils;

namespace Microsoft.DotNet.Cli;

internal static class AgentModeBuildxDispatcher
{
    internal const string ModeVariable = "DOTNET_AGENT_MODE";
    internal const string BuildxPathVariable = "DOTNET_AGENT_BUILDX_PATH";
    internal const string TestxPathVariable = "DOTNET_AGENT_TESTX_PATH";
    internal const string BypassVariable = "DOTNET_AGENT_DISPATCH_BYPASS";

    internal static void ReportFallback(ParseResult parseResult, string reason)
    {
        if (reason is "not-build" or "non-execution" or "recursive-bypass")
        {
            return;
        }
        if (IsDetailed(parseResult) || reason is not ("disabled" or "no-agent"))
        {
            // Keep query stdout machine-readable and avoid repeating notices in nested SDK builds.
            Reporter.Error.WriteLine(reason == "msbuild-property-override"
                ? string.Format(CliCommandStrings.AgentModeToolPropertyOverride,
                    parseResult.CommandResult.Command is TestCommandDefinition ? "testx" : "buildx", reason)
                : string.Format(CliCommandStrings.AgentModeBuildxStock, reason));
        }
    }

    internal static bool TryExecute(ParseResult parseResult, string[]? arguments, CancellationToken cancellationToken,
        out int exitCode, out string reason)
    {
        exitCode = 0;
        reason = "not-build";
        string commandName = parseResult.RootSubCommandResult();
        if (arguments is null || commandName is not ("build" or "test"))
        {
            return false;
        }
        reason = "dispatch-error";
        if (!IsEnabled(Environment.GetEnvironmentVariable, CommandServices.CreateDefault().LLMEnvironmentDetector))
        {
            reason = Environment.GetEnvironmentVariable(BypassVariable) == "1" ? "recursive-bypass"
                : Environment.GetEnvironmentVariable(ModeVariable)?.ToLowerInvariant() is "off" or "false" or "0" ? "disabled"
                : "no-agent";
            return false;
        }
        bool test = commandName == "test";
        string toolName = test ? "testx" : "buildx";
        if (!TryGetToolArguments(parseResult, arguments, Environment.CurrentDirectory, test,
            out string[] toolArguments, out reason))
        {
            return false;
        }
        // The pinned package does not include environment identity in resident-server reuse.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("Configuration")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("Platform")))
        {
            reason = "unsupported-environment";
            return false;
        }

        reason = "dispatch-error";
        string? toolPath = Environment.GetEnvironmentVariable(test ? TestxPathVariable : BuildxPathVariable);
        if (string.IsNullOrWhiteSpace(toolPath))
        {
            string[] aliasArguments = [toolName, .. toolArguments];
            exitCode = Program.ExecuteExternalCommand(aliasArguments, Parser.Parse(aliasArguments), cancellationToken, command =>
            {
                ConfigureCommand(command);
                ReportActivation(parseResult, command.StartInfo, toolName);
            }, error =>
            {
                Reporter.Error.WriteLine(string.Format(CliCommandStrings.AgentModeToolAcquisitionFailed,
                    ToolCommandAliases.GetPackageId(toolName), Environment.NewLine, error.Message.Split('\n', 2)[0].Trim(), ModeVariable));
                return Parser.InvokeAsync(parseResult, cancellationToken).GetAwaiter().GetResult();
            });
            reason = "supported";
            return true;
        }

        ProcessStartInfo startInfo = CreateStartInfo(
            toolPath,
            toolArguments,
            new Muxer().MuxerPath,
            SdkPaths.SdkDirectory,
            toolName);

        ReportActivation(parseResult, startInfo, toolName);
        reason = "supported";
        using Process process = new() { StartInfo = startInfo };
        exitCode = new Utils.Command(process).Execute(cancellationToken).ExitCode;
        return true;
    }

    private static bool IsDetailed(ParseResult parseResult)
        => CommandLoggingContext.IsVerbose || (parseResult.Errors.Count == 0 &&
            (parseResult.CommandResult.Command is TestCommandDefinition test
                ? parseResult.GetValue(test.VerbosityOption)
                : parseResult.GetValue(Parser.RootCommand.BuildCommand.VerbosityOption)) is
                    VerbosityOptions.detailed or VerbosityOptions.d or VerbosityOptions.diagnostic or VerbosityOptions.diag);

    private static void ReportActivation(ParseResult parseResult, ProcessStartInfo startInfo, string toolName)
    {
        Reporter.Output.WriteLine(string.Format(CliCommandStrings.AgentModeToolActivated, toolName));
        if (IsDetailed(parseResult))
        {
            string commandLine = startInfo.ArgumentList.Count > 0
                ? ArgumentEscaper.EscapeAndConcatenateArgArrayForProcessStart([startInfo.FileName, .. startInfo.ArgumentList])
                : ArgumentEscaper.EscapeAndConcatenateArgArrayForProcessStart([startInfo.FileName]) + " " + startInfo.Arguments;
            Reporter.Error.WriteLine(string.Format(CliCommandStrings.AgentModeToolCommand, toolName, commandLine));
        }
    }

    internal static bool IsEnabled(Func<string, string?> getEnvironmentVariable, ILLMEnvironmentDetector detector)
    {
        if (getEnvironmentVariable(BypassVariable) == "1")
        {
            return false;
        }

        string? mode = getEnvironmentVariable(ModeVariable);
        if (string.IsNullOrEmpty(mode) || mode.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return detector.IsLLMEnvironment();
        }

        if (mode.Equals("off", StringComparison.OrdinalIgnoreCase) ||
            mode.Equals("false", StringComparison.OrdinalIgnoreCase) || mode == "0")
        {
            return false;
        }

        if (mode.Equals("on", StringComparison.OrdinalIgnoreCase) ||
            mode.Equals("true", StringComparison.OrdinalIgnoreCase) || mode == "1")
        {
            return true;
        }

        throw new GracefulException(string.Format(CliCommandStrings.AgentModeInvalidMode, mode, ModeVariable));
    }

    private static bool IsToolInvocation(ParseResult parseResult, string[]? arguments, bool test)
        => arguments is { Length: > 0 }
            && (test ? parseResult.CommandResult.Command is TestCommandDefinition
                : parseResult.CommandResult.Command == Parser.RootCommand.BuildCommand)
            && parseResult.Errors.Count == 0
            && parseResult.Action is not InvocableOptionAction { Terminating: true }
            && !parseResult.Tokens.Any(token => token.Type == TokenType.Directive);

    internal static bool TryGetBuildxArguments(
        ParseResult parseResult, string[]? arguments, string workingDirectory, out string[] buildxArguments)
        => TryGetBuildxArguments(parseResult, arguments, workingDirectory, out buildxArguments, out _);

    internal static bool TryGetBuildxArguments(
        ParseResult parseResult, string[]? arguments, string workingDirectory, out string[] buildxArguments, out string reason)
        => TryGetToolArguments(parseResult, arguments, workingDirectory, test: false, out buildxArguments, out reason);

    internal static bool TryGetTestxArguments(
        ParseResult parseResult, string[]? arguments, string workingDirectory, out string[] testxArguments, out string reason)
        => TryGetToolArguments(parseResult, arguments, workingDirectory, test: true, out testxArguments, out reason);

    private static bool TryGetToolArguments(
        ParseResult parseResult, string[]? arguments, string workingDirectory, bool test,
        out string[] toolArguments, out string reason)
    {
        toolArguments = [];
        reason = parseResult.Errors.Count > 0 ? "parse-error" : "non-execution";
        if (!IsToolInvocation(parseResult, arguments, test))
        {
            return false;
        }
        if (test && parseResult.CommandResult.Command is not TestCommandDefinition.VSTest)
        {
            reason = "unsupported-test-runner";
            return false;
        }

        // Use the SDK's expanded tokens, but retain the complete eligibility check before launch.
        arguments = [test ? "test" : "build", .. parseResult.GetSubArgumentsWithResponseFiles(arguments!)];

        // BuildX is not an argv-transparent dotnet build replacement. Unknown forms
        // must remain with the SDK before launching anything, rather than losing a switch or retrying.
        List<string> options = [];
        string? target = null;
        for (int i = 1; i < arguments!.Length; i++)
        {
            string argument = arguments[i];
            if (test && argument == "--")
            {
                options.AddRange(arguments[i..]);
                break;
            }
            if (!argument.StartsWith('-') && !argument.StartsWith('/'))
            {
                if (target is not null)
                {
                    reason = "multiple-targets";
                    return false;
                }
                target = argument;
                continue;
            }
            // Unix absolute paths are operands, not MSBuild slash switches.
            if (Path.IsPathFullyQualified(argument) && (File.Exists(Path.GetFullPath(argument, workingDirectory)) ||
                Directory.Exists(Path.GetFullPath(argument, workingDirectory))))
            {
                if (target is not null) { reason = "multiple-targets"; return false; }
                target = argument;
                continue;
            }
            int separator = argument.IndexOfAny([':', '=']);
            string spelling = separator < 0 ? argument : argument[..separator];
            string name = spelling.TrimStart('-', '/').ToLowerInvariant();
            string? value = separator < 0 ? null : argument[(separator + 1)..];
            reason = "unsupported-option:" + name;
            if (test && GetTestOptionArity(spelling) is int arity)
            {
                if (arity == 0 && value is not null) { return false; }
                options.Add(argument);
                if (arity == 1)
                {
                    if (value is null && ++i < arguments.Length)
                    {
                        value = arguments[i];
                        options.Add(value);
                    }
                    if (string.IsNullOrEmpty(value))
                    {
                        reason = "missing-option-value:" + name;
                        return false;
                    }
                }
                continue;
            }
            bool cliOption = spelling is "-c" or "--configuration" or "-f" or "--framework"
                or "-o" or "--output" or "--artifacts-path" or "--no-restore" or "--no-incremental" or "--no-logo";
            bool msbuildOption = spelling.ToLowerInvariant() is "-p" or "--p" or "/p" or "-property" or "--property"
                or "/property" or "-v" or "--v" or "/v" or "-verbosity" or "--verbosity" or "/verbosity"
                or "-nologo" or "--nologo" or "/nologo";
            if (!cliOption && !msbuildOption) { return false; }
            switch (name)
            {
                case "p" or "property":
                    reason = "msbuild-property-override";
                    return false;
                case "o" or "output" or "artifacts-path":
                    reason = "output-path-override";
                    return false;
                case "c" or "configuration" or "f" or "framework" or "v" or "verbosity":
                    if (spelling != spelling.ToLowerInvariant())
                    {
                        return false;
                    }
                    options.Add(argument);
                    if (value is null && ++i < arguments.Length)
                    {
                        value = arguments[i];
                        options.Add(value);
                    }
                    if (string.IsNullOrEmpty(value))
                    {
                        reason = "missing-option-value:" + name;
                        return false;
                    }
                    // The native client represents typed build dimensions as MSBuild assignments internally.
                    if (name is not ("v" or "verbosity") && value.IndexOfAny([';', ',', '"']) >= 0)
                    {
                        reason = "unsupported-option-value:" + name;
                        return false;
                    }
                    break;
                case "no-incremental" when test:
                    return false;
                case "no-restore" or "no-incremental":
                    if (value is not null) { return false; }
                    options.Add("--" + name);
                    break;
                case "nologo" or "no-logo":
                    if (value is not null) { return false; }
                    options.Add(argument.ToLowerInvariant());
                    break;
                default:
                    return false;
            }
        }

        target = Path.GetFullPath(target ?? workingDirectory, workingDirectory);
        if (Directory.Exists(target) &&
            !SolutionAndProjectUtility.TryGetProjectOrSolutionFilePath(target, out target, out _).SolutionOrProjectFileFound)
        {
            reason = "ambiguous-or-missing-target";
            return false;
        }

        if (!File.Exists(target) ||
            !(Path.GetExtension(target).ToLowerInvariant() is ".csproj" or ".vbproj" or ".sln" or ".slnx" or ".slnf"))
        {
            reason = "unsupported-or-missing-target";
            return false;
        }

        toolArguments = test ? [target, .. options] : [target, "--server", .. options];
        reason = "supported";
        return true;
    }

    private static int? GetTestOptionArity(string spelling) => spelling switch
    {
        "--no-build" or "--list-tests" or "-t" or "--blame" or "--blame-crash"
            or "--blame-crash-collect-always" or "--blame-hang" => 0,
        "--filter" or "--logger" or "-l" or "--results-directory" or "--collect"
            or "--settings" or "-s" or "--diag" or "-d" or "--test-adapter-path"
            or "--blame-crash-dump-type" or "--blame-hang-dump-type" or "--blame-hang-timeout" => 1,
        _ => null,
    };

    internal static ProcessStartInfo CreateStartInfo(
        string? buildxPath, string[] arguments, string dotnetHostPath, string sdkDirectory, string toolName = "buildx")
    {
        if (string.IsNullOrWhiteSpace(buildxPath) || !Path.IsPathFullyQualified(buildxPath) ||
            !File.Exists(buildxPath) ||
            Path.GetFullPath(buildxPath).Equals(Path.GetFullPath(dotnetHostPath),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            Path.GetFullPath(buildxPath).Equals(Path.Combine(sdkDirectory, "dotnet.dll"),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new GracefulException(string.Format(CliCommandStrings.AgentModeToolInvalidPath,
                toolName == "testx" ? TestxPathVariable : BuildxPathVariable, toolName));
        }

        bool managed = Path.GetExtension(buildxPath).Equals(".dll", StringComparison.OrdinalIgnoreCase);
        ProcessStartInfo startInfo = new(managed ? dotnetHostPath : buildxPath)
        {
            UseShellExecute = false,
            WorkingDirectory = Environment.CurrentDirectory,
        };
        if (managed)
        {
            startInfo.ArgumentList.Add(buildxPath);
        }
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        ConfigureStartInfo(startInfo, dotnetHostPath, sdkDirectory);
        return startInfo;
    }

    internal static void ConfigureCommand(Utils.Command command)
        => ConfigureStartInfo(command.StartInfo, new Muxer().MuxerPath, SdkPaths.SdkDirectory);

    private static void ConfigureStartInfo(ProcessStartInfo startInfo, string dotnetHostPath, string sdkDirectory)
    {
        startInfo.WorkingDirectory = Environment.CurrentDirectory;
        string dotnetRoot = Path.GetDirectoryName(dotnetHostPath)!;
        startInfo.Environment[BypassVariable] = "1";
        startInfo.Environment["BUILDX_SDK_PATH"] = sdkDirectory;
        startInfo.Environment["DOTNET_HOST_PATH"] = dotnetHostPath;
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["PATH"] = dotnetRoot + Path.PathSeparator + startInfo.Environment["PATH"];
        foreach (string name in startInfo.Environment.Keys.Where(name =>
            name.StartsWith("DOTNET_ROOT", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            startInfo.Environment.Remove(name);
        }
        startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;
        startInfo.Environment["DOTNET_ROLL_FORWARD_TO_PRERELEASE"] = "1";
    }
}
