// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using Microsoft.DotNet.Cli.Commands.Test;

namespace Microsoft.DotNet.Cli;

[TestClass]
public class AgentModeTestxTests : SdkTest
{
    [TestMethod]
    public void PreservesVSTestOptionsAndRunnerArguments()
    {
        string directory = TestAssetsManager.CreateTestDirectory().Path;
        string project = Path.Combine(directory, "Tests.csproj");
        File.WriteAllText(project, "<Project />");
        string[] args = ["test", "Tests.csproj", "-c", "Release", "--no-restore",
            "--filter", "Name=Test with spaces", "--logger", "console;verbosity=detailed",
            "--", "RunConfiguration.TestSessionTimeout=1000"];

        AgentModeBuildxDispatcher.TryGetTestxArguments(ParseVSTest(args), args, directory,
            out string[] translated, out string reason).Should().BeTrue();

        translated.Should().Equal([project, .. args.Skip(2)]);
        reason.Should().Be("supported");
    }

    [TestMethod]
    [DataRow("--no-build")]
    [DataRow("--list-tests")]
    [DataRow("--blame")]
    [DataRow("--blame-crash")]
    [DataRow("--blame-hang")]
    public void DiscoversAnImplicitTestProject(string option)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: option).Path;
        string project = Path.Combine(directory, "Tests.csproj");
        File.WriteAllText(project, "<Project />");
        string[] args = ["test", option];

        AgentModeBuildxDispatcher.TryGetTestxArguments(ParseVSTest(args), args, directory,
            out string[] translated, out _).Should().BeTrue();

        translated.Should().Equal(project, option);
    }

    [TestMethod]
    [DataRow("-p:Example=value", "msbuild-property-override")]
    [DataRow("--output=out", "output-path-override")]
    [DataRow("--artifacts-path=out", "output-path-override")]
    [DataRow("--runtime=win-x64", "unsupported-option:runtime")]
    [DataRow("--device=phone", "unsupported-option:device")]
    [DataRow("--disable-build-servers", "unsupported-option:disable-build-servers")]
    [DataRow("--no-dependencies", "unsupported-option:no-dependencies")]
    [DataRow("-e:Example=value", "unsupported-option:e")]
    [DataRow("--no-incremental", "unsupported-option:no-incremental")]
    [DataRow("-bl:requested.binlog", "unsupported-option:bl")]
    public void UnqualifiedBuildSemanticsRemainStock(string argument, string expectedReason)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: expectedReason).Path;
        File.WriteAllText(Path.Combine(directory, "Tests.csproj"), "<Project />");
        string[] args = ["test", argument];

        AgentModeBuildxDispatcher.TryGetTestxArguments(ParseVSTest(args), args, directory,
            out string[] translated, out string reason).Should().BeFalse();

        translated.Should().BeEmpty();
        reason.Should().Be(expectedReason);
    }

    [TestMethod]
    [DataRow("Tests.dll")]
    [DataRow("app.cs")]
    public void BuiltAssembliesAndFileBasedInputsRemainStock(string name)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: name).Path;
        File.WriteAllText(Path.Combine(directory, name), "");
        string[] args = ["test", name];

        AgentModeBuildxDispatcher.TryGetTestxArguments(ParseVSTest(args), args, directory,
            out _, out string reason).Should().BeFalse();
        reason.Should().Be("unsupported-or-missing-target");
    }

    [TestMethod]
    public void MicrosoftTestingPlatformRemainsWithItsOriginalRunner()
    {
        string[] args = ["test"];
        var command = new TestCommandDefinition.MicrosoftTestingPlatform();
        RootCommand root = new();
        root.Subcommands.Add(command);
        var result = root.Parse(args);

        AgentModeBuildxDispatcher.TryGetTestxArguments(result, args, TestAssetsManager.CreateTestDirectory().Path,
            out _, out string reason).Should().BeFalse();
        reason.Should().Be("unsupported-test-runner");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void MissingTestxRunsTheOriginalVSTestTargetAndPreservesItsResult(bool testFails)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: testFails.ToString()).Path;
        File.WriteAllText(Path.Combine(directory, "Tests.csproj"), $"""
            <Project>
              <Target Name="VSTest">
                <Message Text="original-vstest-target" Importance="High" />
                <Error Text="stock-test-failure" Condition="'{testFails}' == 'True'" />
              </Target>
            </Project>
            """);
        string feed = Directory.CreateDirectory(Path.Combine(directory, "empty-feed")).FullName;
        File.WriteAllText(Path.Combine(directory, "NuGet.Config"), $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="empty" value="{feed}" />
              </packageSources>
            </configuration>
            """);

        var result = new DotnetCommand(Log, "test", "Tests.csproj", "--no-restore")
            .WithWorkingDirectory(directory)
            .WithEnvironmentVariable("DOTNET_CLI_ENABLEAOT", "false")
            .WithEnvironmentVariable("DOTNET_TEST_RUNNER", "VSTest")
            .WithEnvironmentVariable("AI_AGENT", "github_copilot_app_agent")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.ModeVariable, "auto")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.BypassVariable, "")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.TestxPathVariable, "")
            .WithEnvironmentVariable("NUGET_PACKAGES", Path.Combine(directory, "packages"))
            .Execute();

        result.ExitCode.Should().Be(testFails ? 1 : 0);
        result.StdOut.Should().Contain("original-vstest-target").And.NotContain("using experimental testx");
        result.StdErr.Should().Contain("tool-acquisition-failed").And.Contain("Microsoft.DotNet.TestX");
    }

    private static ParseResult ParseVSTest(string[] args)
    {
        RootCommand root = new();
        root.Subcommands.Add(new TestCommandDefinition.VSTest());
        return root.Parse(args);
    }
}
