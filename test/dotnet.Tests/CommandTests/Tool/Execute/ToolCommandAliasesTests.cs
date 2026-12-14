// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.DotNet.Cli.Commands.Dnx;
using Microsoft.DotNet.Cli.Commands.Tool.Execute;
using Parser = Microsoft.DotNet.Cli.Parser;

namespace Microsoft.DotNet.Tests.ParserTests;

[TestClass]
public class ToolCommandAliasesTests : SdkTest
{
    [TestMethod]
    [DataRow("buildx", "Microsoft.DotNet.BuildX")]
    [DataRow("testx", "Microsoft.DotNet.TestX")]
    public void AliasesUseTheSharedDnxCommandWithoutOverridingSources(string command, string packageId)
    {
        string[] args = [command, "App with spaces.csproj", "--no-server", "--", "--filter", "Name=A"];

        var result = ToolCommandAliases.TryParseAsToolExecute(Parser.Parse(args), args);

        result.Should().NotBeNull();
        result!.Errors.Should().BeEmpty();
        var definition = Assert.IsExactInstanceOfType<DnxCommandDefinition>(result.CommandResult.Command);
        result.GetValue(definition.PackageIdentityArgument).Id.Should().Be(packageId);
        result.GetValue(definition.PrereleaseOption).Should().BeTrue();
        result.GetValue(definition.SourceOption).Should().BeNullOrEmpty();
        result.GetValue(definition.CommandArgument).Should().Equal(
            "App with spaces.csproj", "--no-server", "--", "--filter", "Name=A");
    }

    [TestMethod]
    [DataRow("build")]
    [DataRow("BuildX")]
    [DataRow("unknowntool")]
    public void OtherCommandsAreNotReparsed(string command)
    {
        string[] args = [command];
        ToolCommandAliases.TryParseAsToolExecute(Parser.Parse(args), args).Should().BeNull();
    }

    [TestMethod]
    [DataRow("buildx")]
    [DataRow("testx")]
    public void AliasesExpandResponseFilesAndRetainRunnerSeparators(string alias)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: alias).Path;
        string responseFile = Path.Combine(directory, "tool.rsp");
        File.WriteAllLines(responseFile, ["App with spaces.csproj", "--", "--filter", "Name=A B"]);
        string[] args = ["-d", alias, "@" + responseFile];

        var result = ToolCommandAliases.TryParseAsToolExecute(Parser.Parse(args), args);

        result.Should().NotBeNull();
        result!.Errors.Should().BeEmpty();
        var definition = Assert.IsExactInstanceOfType<DnxCommandDefinition>(result.CommandResult.Command);
        result.GetValue(definition.CommandArgument).Should().Equal(
            "App with spaces.csproj", "--", "--filter", "Name=A B");
    }

    [TestMethod]
    [DataRow("buildx", false)]
    [DataRow("buildx", true)]
    [DataRow("testx", false)]
    [DataRow("testx", true)]
    public void ExistingCommandsTakePrecedenceAndTheirFailuresAreNotRetried(string alias, bool aot)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: alias).Path;
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(directory, $"dotnet-{alias}.cmd"),
                "@echo off\r\nif not \"%__DOTNET_AGENT_DISPATCH_BYPASS%\"==\"1\" exit /b 31\r\necho installed-tool %*\r\necho sdk=%BUILDX_SDK_PATH%\r\nexit /b 37\r\n");
        }
        else
        {
            string path = Path.Combine(directory, $"dotnet-{alias}");
            File.WriteAllText(path, "#!/bin/sh\n[ \"$__DOTNET_AGENT_DISPATCH_BYPASS\" = 1 ] || exit 31\nprintf 'installed-tool %s\\n' \"$*\"\nprintf 'sdk=%s\\n' \"$BUILDX_SDK_PATH\"\nexit 37\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        string responseFile = Path.Combine(directory, "tool.rsp");
        File.WriteAllLines(responseFile, ["App.csproj", "--no-server"]);
        var result = new DotnetCommand(Log, "-d", alias, "@" + responseFile)
            .WithWorkingDirectory(directory)
            .WithEnvironmentVariable("PATH", directory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"))
            .WithEnvironmentVariable("DOTNET_CLI_ENABLEAOT", aot.ToString())
            .WithEnvironmentVariable("DOTNET_AGENT_MODE", "off")
            .Execute();

        result.ExitCode.Should().Be(37);
        result.StdOut.Should().Contain("installed-tool App.csproj --no-server")
            .And.Contain("sdk=" + SdkTestContext.Current.ToolsetUnderTest.SdkFolderUnderTest);
    }

    [TestMethod]
    [DataRow("buildx", "Microsoft.DotNet.BuildX")]
    [DataRow("testx", "Microsoft.DotNet.TestX")]
    public void UnresolvedAliasesUseTheCurrentNuGetConfiguration(string alias, string packageId)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: alias).Path;
        string feed = Directory.CreateDirectory(Path.Combine(directory, "feed")).FullName;
        File.WriteAllText(Path.Combine(directory, "NuGet.Config"), $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="empty" value="{feed}" />
              </packageSources>
            </configuration>
            """);

        var result = new DotnetCommand(Log, alias, "App.csproj")
            .WithWorkingDirectory(directory)
            .WithEnvironmentVariable("NUGET_PACKAGES", Path.Combine(directory, "packages"))
            .WithEnvironmentVariable("DOTNET_CLI_HOME", Path.Combine(directory, "home"))
            .WithEnvironmentVariable("DOTNET_CLI_ENABLEAOT", "false")
            .WithEnvironmentVariable("DOTNET_AGENT_MODE", "off")
            .WithEnvironmentVariable("DOTNET_ADD_GLOBAL_TOOLS_TO_PATH", "0")
            .WithEnvironmentVariable("DOTNET_GENERATE_ASPNET_CERTIFICATE", "0")
            .Execute();

        result.Should().Fail();
        result.StdErr.Should().ContainEquivalentOf(packageId);
    }
}
