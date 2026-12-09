// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.DotNet.Cli.Utils;
using Moq;

namespace Microsoft.DotNet.Cli;

[TestClass]
public class AgentModeBuildxTests : SdkTest
{
    [TestMethod]
    [DataRow(null, true, true, true)]
    [DataRow("auto", true, true, true)]
    [DataRow(null, false, true, false)]
    [DataRow("auto", true, false, true)]
    [DataRow("off", true, true, false)]
    [DataRow("FALSE", true, true, false)]
    [DataRow("0", true, true, false)]
    [DataRow("on", false, false, true)]
    [DataRow("TRUE", false, true, true)]
    [DataRow("1", false, true, true)]
    public void EnablementUsesTheSharedDetector(string? mode, bool detected, bool provisioned, bool expected)
    {
        string? GetEnvironmentVariable(string name) => name switch
        {
            AgentModeBuildxDispatcher.ModeVariable => mode,
            AgentModeBuildxDispatcher.BuildxPathVariable => provisioned ? "provisioned" : null,
            _ => null
        };
        ILLMEnvironmentDetector detector = Mock.Of<ILLMEnvironmentDetector>(d => d.IsLLMEnvironment() == detected);

        AgentModeBuildxDispatcher.IsEnabled(GetEnvironmentVariable, detector).Should().Be(expected);
    }

    [TestMethod]
    public void BypassPrecedesModeValidation()
    {
        AgentModeBuildxDispatcher.IsEnabled(
            name => name == AgentModeBuildxDispatcher.BypassVariable ? "1" : "invalid",
            Mock.Of<ILLMEnvironmentDetector>()).Should().BeFalse();

        Action invalidMode = () => AgentModeBuildxDispatcher.IsEnabled(
            _ => "invalid", Mock.Of<ILLMEnvironmentDetector>());
        invalidMode.Should().Throw<GracefulException>();
    }

    [TestMethod]
    public void TranslatesSupportedArgumentsWithoutSplittingValues()
    {
        string directory = TestAssetsManager.CreateTestDirectory().Path;
        string project = Path.Combine(directory, "My App.csproj");
        File.WriteAllText(project, "<Project />");
        string[] arguments = [
            "build", "My App.csproj", "-c", "Release", "-f", ToolsetInfo.CurrentTargetFramework,
            "--no-restore", "-v", "quiet"
        ];

        AgentModeBuildxDispatcher.TryGetBuildxArguments(
            Parser.Parse(arguments), arguments, directory, out string[] translated).Should().BeTrue();
        translated.Should().Equal(
            project, "--server", "-c", "Release", "-f", ToolsetInfo.CurrentTargetFramework,
            "--no-restore", "-v", "quiet");
    }

    [TestMethod]
    [DataRow("--configuration=Release", "--configuration=Release")]
    [DataRow("-c:Release", "-c:Release")]
    [DataRow("--framework=net11.0", "--framework=net11.0")]
    [DataRow("-f:net11.0", "-f:net11.0")]
    [DataRow("--no-incremental", "--no-incremental")]
    public void PreservesNativeCompatibleOptions(string argument, string expected)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: argument.Replace(':', '_')).Path;
        string project = Path.Combine(directory, "App.csproj");
        File.WriteAllText(project, "<Project />");
        string[] arguments = ["build", argument];
        AgentModeBuildxDispatcher.TryGetBuildxArguments(Parser.Parse(arguments), arguments, directory,
            out string[] translated, out string reason).Should().BeTrue();
        translated.Should().Equal(project, "--server", expected);
        reason.Should().Be("supported");
    }

    [TestMethod]
    [DataRow("-v:minimal")]
    [DataRow("/v:minimal")]
    [DataRow("--verbosity=minimal")]
    [DataRow("-verbosity:minimal")]
    public void PreservesNativeVerbosity(string argument)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: argument.Replace(':', '_')).Path;
        string project = Path.Combine(directory, "App.csproj");
        File.WriteAllText(project, "<Project />");
        string[] arguments = ["build", argument];
        AgentModeBuildxDispatcher.TryGetBuildxArguments(Parser.Parse(arguments), arguments, directory,
            out string[] translated).Should().BeTrue();
        translated.Should().Equal(project, "--server", argument);
    }

    [TestMethod]
    [DataRow("--nologo")]
    [DataRow("--no-logo")]
    [DataRow("-nologo")]
    [DataRow("/nologo")]
    public void ForwardsNativeLogoSuppression(string argument)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: argument).Path;
        string project = Path.Combine(directory, "App.csproj");
        File.WriteAllText(project, "<Project />");
        string[] arguments = ["build", argument];
        AgentModeBuildxDispatcher.TryGetBuildxArguments(Parser.Parse(arguments), arguments, directory,
            out string[] translated).Should().BeTrue();
        translated.Should().Equal(project, "--server", argument);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ExplicitPropertiesRemainStockRegardlessOfPosition(bool propertyFirst)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: propertyFirst.ToString()).Path;
        string project = Path.Combine(directory, "App.csproj");
        File.WriteAllText(project, "<Project />");
        string[] arguments = propertyFirst
            ? ["build", "-p:Configuration=Debug", "-c", "Release"]
            : ["build", "-c", "Release", "-p:Configuration=Debug"];
        AgentModeBuildxDispatcher.TryGetBuildxArguments(Parser.Parse(arguments), arguments, directory,
            out string[] translated, out string reason).Should().BeFalse();
        translated.Should().BeEmpty();
        reason.Should().Be("msbuild-property-override");
    }

    [TestMethod]
    public void PreservesRepeatedVerbosityOrder()
    {
        string directory = TestAssetsManager.CreateTestDirectory().Path;
        string project = Path.Combine(directory, "App.csproj");
        File.WriteAllText(project, "<Project />");
        string[] arguments = ["build", "-c", "Release", "-f", "net11.0", "-v:q", "-v", "minimal"];
        AgentModeBuildxDispatcher.TryGetBuildxArguments(Parser.Parse(arguments), arguments, directory,
            out string[] translated).Should().BeTrue();
        translated.Should().Equal([project, "--server", .. arguments.Skip(1)]);
    }

    [TestMethod]
    [DataRow("-o")]
    [DataRow("--output")]
    [DataRow("--artifacts-path")]
    public void OutputOverridesStayWithTheSdk(string option)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: option).Path;
        string project = Path.Combine(directory, "App.csproj");
        File.WriteAllText(project, "<Project />");
        string[] arguments = ["build", option, "output with spaces"];
        AgentModeBuildxDispatcher.TryGetBuildxArguments(Parser.Parse(arguments), arguments, directory,
            out string[] translated, out string reason).Should().BeFalse();
        translated.Should().BeEmpty();
        reason.Should().Be("output-path-override");
    }

    [TestMethod]
    [DataRow("--no-dependencies", "unsupported-option:no-dependencies")]
    [DataRow("--force", "unsupported-option:force")]
    [DataRow("--version-suffix=demo", "unsupported-option:version-suffix")]
    [DataRow("/t:test", "unsupported-option:t")]
    [DataRow("-bl:requested.binlog", "unsupported-option:bl")]
    [DataRow("/p:BuildProjectReferences=false", "msbuild-property-override")]
    [DataRow("-p:Platform=Any CPU", "msbuild-property-override")]
    [DataRow("-p:IsImplicitlyTriggeredBuild=false", "msbuild-property-override")]
    [DataRow("-p:TargetFramework=", "msbuild-property-override")]
    [DataRow("-p:A=1;B=2", "msbuild-property-override")]
    [DataRow("-p:Example=\"a,b\"", "msbuild-property-override")]
    [DataRow("/property:SkipBunCompile=true", "msbuild-property-override")]
    [DataRow("--p:Example=a=b", "msbuild-property-override")]
    [DataRow("-property:Example=hello world", "msbuild-property-override")]
    [DataRow("--property:Configuration=Release", "msbuild-property-override")]
    [DataRow("--output=out", "output-path-override")]
    [DataRow("--artifacts-path:out", "output-path-override")]
    [DataRow("--configuration=Debug;Optimize=true", "unsupported-option-value:configuration")]
    [DataRow("--configuration=Debug,Release", "unsupported-option-value:configuration")]
    [DataRow("--configuration=\"Debug\"", "unsupported-option-value:configuration")]
    [DataRow("-f:net11.0;Optimize=true", "unsupported-option-value:f")]
    [DataRow("/V:minimal", "unsupported-option:v")]
    public void ReportsIncompatibleSemanticsBeforeLaunching(string argument, string expectedReason)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: expectedReason.Replace(':', '_')).Path;
        File.WriteAllText(Path.Combine(directory, "App.csproj"), "<Project />");
        string[] arguments = ["build", argument];
        AgentModeBuildxDispatcher.TryGetBuildxArguments(Parser.Parse(arguments), arguments, directory,
            out string[] translated, out string reason).Should().BeFalse();
        translated.Should().BeEmpty();
        reason.Should().Be(expectedReason);
    }

    [TestMethod]
    [DataRow("App.csproj")]
    [DataRow("App.vbproj")]
    [DataRow("App.sln")]
    [DataRow("App.slnx")]
    [DataRow("App.slnf")]
    public void ResolvesAnUnambiguousImplicitTarget(string fileName)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: fileName).Path;
        string target = Path.Combine(directory, fileName);
        File.WriteAllText(target, "<Project />");
        string[] arguments = ["build"];

        AgentModeBuildxDispatcher.TryGetBuildxArguments(
            Parser.Parse(arguments), arguments, directory, out string[] translated).Should().BeTrue();
        translated.Should().Equal(target, "--server");
    }

    [TestMethod]
    public void LeavesAmbiguousAndMissingTargetsWithTheSdk()
    {
        string directory = TestAssetsManager.CreateTestDirectory().Path;
        string[] arguments = ["build"];
        AgentModeBuildxDispatcher.TryGetBuildxArguments(
            Parser.Parse(arguments), arguments, directory, out _).Should().BeFalse();

        File.WriteAllText(Path.Combine(directory, "First.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(directory, "Second.csproj"), "<Project />");
        AgentModeBuildxDispatcher.TryGetBuildxArguments(
            Parser.Parse(arguments), arguments, directory, out _).Should().BeFalse();
    }

    [TestMethod]
    [DataRow("build --help")]
    [DataRow("build [parse]")]
    [DataRow("build @build.rsp")]
    [DataRow("build --getProperty:TargetFramework")]
    [DataRow("build -t:Clean")]
    [DataRow("build --disable-build-servers")]
    [DataRow("build --runtime win-x64")]
    [DataRow("build --verbosity invalid")]
    [DataRow("build -c Debug --configuration=Release")]
    [DataRow("build App.csproj Another.csproj")]
    [DataRow("build missing.csproj")]
    [DataRow("test App.csproj")]
    [DataRow("restore App.csproj")]
    public void LeavesUnsupportedFormsWithTheSdk(string command)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: command.Replace(' ', '_').Replace(':', '_')).Path;
        File.WriteAllText(Path.Combine(directory, "App.csproj"), "<Project />");
        string[] arguments = command.Split(' ');

        AgentModeBuildxDispatcher.TryGetBuildxArguments(
            Parser.Parse(arguments), arguments, directory, out _).Should().BeFalse();
    }

    [TestMethod]
    public void ExpandsResponseFilesAfterLeadingRootOptions()
    {
        string directory = TestAssetsManager.CreateTestDirectory().Path;
        string project = Path.Combine(directory, "App.csproj");
        File.WriteAllText(project, "<Project />");
        string responseFile = Path.Combine(directory, "build.rsp");
        File.WriteAllLines(responseFile, ["build", "App.csproj", "-c", "Release with spaces", "--no-restore"]);
        string[] args = ["-d", "@" + responseFile];

        AgentModeBuildxDispatcher.TryGetBuildxArguments(Parser.Parse(args), args, directory,
            out string[] translated, out _).Should().BeTrue();

        translated.Should().Equal(project, "--server", "-c", "Release with spaces", "--no-restore");
    }

    [TestMethod]
    [DataRow("-p:Example=value", "msbuild-property-override")]
    [DataRow("--output=out", "output-path-override")]
    [DataRow("--disable-build-servers", "unsupported-option:disable-build-servers")]
    public void ExpandedIncompatibleOptionsStillRemainStock(string argument, string expectedReason)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: expectedReason).Path;
        File.WriteAllText(Path.Combine(directory, "App.csproj"), "<Project />");
        string responseFile = Path.Combine(directory, "build.rsp");
        File.WriteAllLines(responseFile, ["build", argument]);
        string[] args = ["@" + responseFile];

        AgentModeBuildxDispatcher.TryGetBuildxArguments(Parser.Parse(args), args, directory,
            out string[] translated, out string reason).Should().BeFalse();

        translated.Should().BeEmpty();
        reason.Should().Be(expectedReason);
    }

    [TestMethod]
    [DataRow("buildx.dll", true)]
    [DataRow("buildx.exe", false)]
    [ResourceLock(WellKnownResources.CurrentDirectory)]
    public void PinsTheSelectedSdkAndPreventsRecursiveDispatch(string fileName, bool managed)
    {
        string directory = TestAssetsManager.CreateTestDirectory(identifier: fileName).Path;
        string executable = Path.Combine(directory, fileName);
        File.WriteAllText(executable, "");
        string host = SdkTestContext.Current.ToolsetUnderTest.DotNetHostPath;
        string sdk = Path.Combine(directory, "sdk");
        string[] arguments = ["App with spaces.csproj", "--server", "-p:Example=hello world"];

        var startInfo = AgentModeBuildxDispatcher.CreateStartInfo(executable, arguments, host, sdk);

        startInfo.FileName.Should().Be(managed ? host : executable);
        startInfo.ArgumentList.Should().Equal(managed ? [executable, .. arguments] : arguments);
        startInfo.UseShellExecute.Should().BeFalse();
        startInfo.WorkingDirectory.Should().Be(Environment.CurrentDirectory);
        startInfo.Environment[AgentModeBuildxDispatcher.BypassVariable].Should().Be("1");
        startInfo.Environment["BUILDX_SDK_PATH"].Should().Be(sdk);
        startInfo.Environment["DOTNET_HOST_PATH"].Should().Be(host);
        startInfo.Environment["DOTNET_ROOT"].Should().Be(Path.GetDirectoryName(host));
        startInfo.Environment["PATH"].Should().StartWith(Path.GetDirectoryName(host) + Path.PathSeparator);
    }

    [TestMethod]
    public void RejectsUnprovisionedOrRecursiveExecutables()
    {
        string host = SdkTestContext.Current.ToolsetUnderTest.DotNetHostPath;
        foreach (string? path in new[] { null, "relative.exe", Path.Combine(Path.GetDirectoryName(host)!, "missing.exe"), host })
        {
            Action create = () => AgentModeBuildxDispatcher.CreateStartInfo(path, [], host, Path.GetDirectoryName(host)!);
            create.Should().Throw<GracefulException>();
        }
    }

    [TestMethod]
    [DataRow(false, "minimal")]
    [DataRow(true, "minimal")]
    [DataRow(false, "diag")]
    [DataRow(true, "diag")]
    public void TheRedistHostDispatchesAndPreservesTheChildExitCode(bool aot, string verbosity)
    {
        var asset = TestAssetsManager.CopyTestAsset("TestAppSimple", identifier: aot + verbosity).WithSource();
        File.WriteAllText(Path.Combine(asset.Path, "Program.cs"), """
            System.Console.WriteLine("buildx-probe");
            System.Console.WriteLine(System.Environment.GetEnvironmentVariable("DOTNET_AGENT_DISPATCH_BYPASS"));
            System.Console.WriteLine(System.Environment.GetEnvironmentVariable("BUILDX_SDK_PATH"));
            System.Console.WriteLine(System.Environment.CurrentDirectory);
            foreach (string argument in args) System.Console.WriteLine(argument);
            return 37;
            """);
        new DotnetBuildCommand(Log, asset.Path)
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.ModeVariable, "off")
            .Execute("-c", "Debug").Should().Pass();
        string probe = Path.Combine(
            OutputPathCalculator.FromProject(asset.Path).GetOutputDirectory(configuration: "Debug"), "TestAppSimple.dll");

        var result = new DotnetCommand(Log)
            .WithWorkingDirectory(asset.Path)
            .WithEnvironmentVariable("DOTNET_CLI_ENABLEAOT", aot.ToString())
            .WithEnvironmentVariable("DOTNET_CLI_TELEMETRY_OPTOUT", "1")
            .WithEnvironmentVariable("AI_AGENT", "github_copilot_app_agent")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.ModeVariable, "")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.BypassVariable, "")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.BuildxPathVariable, probe)
            .Execute("build", "-c", "Release with spaces", "-v:" + verbosity);

        result.ExitCode.Should().Be(37);
        if (verbosity == "diag")
        {
            result.StdErr.Should().Contain("Release with spaces");
        }
        else
        {
            result.StdErr.Should().NotContain("Release with spaces");
        }
        result.StdOut.Should().Contain("buildx-probe")
            .And.Contain("1" + Environment.NewLine)
            .And.Contain(asset.Path)
            .And.Contain("--server")
            .And.Contain("-c" + Environment.NewLine + "Release with spaces")
            .And.NotContain("-p:Configuration=");
        result.StdOut.Should().NotContain("Microsoft.DotNet.BuildX");
        if (!SdkTestContext.IsLocalized())
        {
            result.StdOut.Should().Contain("Agent mode: using experimental buildx.");
            if (verbosity == "diag")
            {
                result.StdErr.Should().Contain("Agent mode buildx command:");
            }
        }
    }

    [TestMethod]
    [DataRow("minimal")]
    [DataRow("detailed")]
    public void ExplainsStockFallbackOnTheConsoleAndPreservesFailure(string verbosity)
    {
        var asset = TestAssetsManager.CopyTestAsset("TestAppSimple", identifier: verbosity).WithSource();
        var result = new DotnetCommand(Log).WithWorkingDirectory(asset.Path)
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.ModeVariable, "on")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.BuildxPathVariable, "not-a-tool")
            .Execute("build", "--no-dependencies", "--no-restore", "-v:" + verbosity);
        result.ExitCode.Should().NotBe(0);
        result.StdOut.Should().NotContain("Agent mode: using experimental buildx.");
        result.StdErr.Should().Contain("unsupported-option:no-dependencies").And.NotContain("not-a-tool");
        if (!SdkTestContext.IsLocalized())
        {
            result.StdErr.Should().Contain("Agent mode: using the stock SDK (unsupported-option:no-dependencies).");
        }

    }

    [TestMethod]
    [DataRow("-p:Example=hello world")]
    [DataRow("/property:Example=hello world")]
    [DataRow("--property:Configuration=Release")]
    public void ExplainsPropertyOverridesWithoutLaunchingTheTool(string property)
    {
        var asset = TestAssetsManager.CopyTestAsset("TestAppSimple", identifier: property.Replace(':', '_')).WithSource();
        var result = new DotnetCommand(Log).WithWorkingDirectory(asset.Path)
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.ModeVariable, "on")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.BuildxPathVariable, "not-a-tool")
            .Execute("build", property, "--no-restore");
        result.ExitCode.Should().NotBe(0);
        result.StdErr.Should().NotContain("hello world").And.NotContain("not-a-tool");
        result.StdErr.Should().Contain("(msbuild-property-override)");
        if (!SdkTestContext.IsLocalized())
        {
            result.StdErr.Should().Contain("buildx skipped due to MSBuild property override");
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AgentBuildsAcquireTheToolAndPreserveItsContextAndFailure(bool aot)
    {
        var asset = CreateToolFeed("Microsoft.DotNet.BuildX", "dotnet-buildx", aot.ToString());
        File.WriteAllText(Path.Combine(asset.Path, "App.csproj"), "<Project />");
        string responseFile = Path.Combine(asset.Path, "build.rsp");
        File.WriteAllLines(responseFile, ["build", "App.csproj", "-c", "Release with spaces"]);

        var result = new DotnetCommand(Log, "-d", "@" + responseFile)
            .WithWorkingDirectory(asset.Path)
            .WithEnvironmentVariable("DOTNET_CLI_ENABLEAOT", aot.ToString())
            .WithEnvironmentVariable("DOTNET_CLI_TELEMETRY_OPTOUT", "1")
            .WithEnvironmentVariable("AI_AGENT", "github_copilot_app_agent")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.ModeVariable, "")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.BypassVariable, "")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.BuildxPathVariable, "")
            .WithEnvironmentVariable("NUGET_PACKAGES", Path.Combine(asset.Path, "packages"))
            .Execute();

        result.ExitCode.Should().Be(37);
        result.StdOut.Should().Contain("acquired-tool")
            .And.Contain("bypass=1")
            .And.Contain("sdk=" + SdkTestContext.Current.ToolsetUnderTest.SdkFolderUnderTest)
            .And.Contain("host=" + SdkTestContext.Current.ToolsetUnderTest.DotNetHostPath)
            .And.Contain("cwd=" + asset.Path)
            .And.Contain("--server")
            .And.Contain("-c" + Environment.NewLine + "Release with spaces");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AcquisitionFailureRunsTheOriginalBuildAndPreservesItsResult(bool compilationFails)
    {
        var asset = TestAssetsManager.CopyTestAsset("TestAppSimple", identifier: compilationFails.ToString()).WithSource();
        if (compilationFails)
        {
            File.WriteAllText(Path.Combine(asset.Path, "Program.cs"), "this is not valid C#;");
        }
        string feed = Directory.CreateDirectory(Path.Combine(asset.Path, "empty-feed")).FullName;
        File.WriteAllText(Path.Combine(asset.Path, "NuGet.Config"), $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="empty" value="{feed}" />
              </packageSources>
            </configuration>
            """);

        var result = new DotnetCommand(Log, "build")
            .WithWorkingDirectory(asset.Path)
            .WithEnvironmentVariable("AI_AGENT", "github_copilot_app_agent")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.ModeVariable, "auto")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.BypassVariable, "")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.BuildxPathVariable, "")
            .WithEnvironmentVariable("NUGET_PACKAGES", Path.Combine(asset.Path, "packages"))
            .Execute();

        if (compilationFails)
        {
            result.Should().Fail();
            result.StdOut.Should().Contain("error CS");
        }
        else
        {
            result.Should().Pass();
            File.Exists(Path.Combine(asset.Path, "bin", "Debug", ToolsetInfo.CurrentTargetFramework, "TestAppSimple.dll"))
                .Should().BeTrue();
        }
        result.StdErr.Should().Contain("tool-acquisition-failed")
            .And.Contain("Microsoft.DotNet.BuildX")
            .And.Contain(AgentModeBuildxDispatcher.ModeVariable + "=off");
        result.StdOut.Should().NotContain("Agent mode: using experimental buildx.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TestCommandsAcquireTestxWithoutChangingTheRunnerArguments(bool aot)
    {
        var asset = CreateToolFeed("Microsoft.DotNet.TestX", "dotnet-testx", aot.ToString());
        File.WriteAllText(Path.Combine(asset.Path, "Tests.csproj"), "<Project />");

        var result = new DotnetCommand(Log, "test", "Tests.csproj", "--filter", "Name=Test with spaces",
            "--", "RunConfiguration.TestSessionTimeout=1000")
            .WithWorkingDirectory(asset.Path)
            .WithEnvironmentVariable("DOTNET_CLI_ENABLEAOT", aot.ToString())
            .WithEnvironmentVariable("DOTNET_TEST_RUNNER", "VSTest")
            .WithEnvironmentVariable("AI_AGENT", "github_copilot_app_agent")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.ModeVariable, "auto")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.BypassVariable, "")
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.TestxPathVariable, "")
            .WithEnvironmentVariable("NUGET_PACKAGES", Path.Combine(asset.Path, "packages"))
            .Execute();

        result.ExitCode.Should().Be(37);
        result.StdOut.Should().Contain("acquired-tool")
            .And.Contain("bypass=1")
            .And.Contain("sdk=" + SdkTestContext.Current.ToolsetUnderTest.SdkFolderUnderTest)
            .And.Contain("--filter" + Environment.NewLine + "Name=Test with spaces")
            .And.Contain("--" + Environment.NewLine + "RunConfiguration.TestSessionTimeout=1000")
            .And.NotContain("--server");
    }

    private TestAsset CreateToolFeed(string packageId, string commandName, string identifier)
    {
        const string projectName = "AgentToolProbe";
        TestProject project = new(projectName)
        {
            TargetFrameworks = ToolsetInfo.CurrentTargetFramework,
            IsExe = true,
        };
        project.AdditionalProperties["PackAsTool"] = "true";
        project.AdditionalProperties["PackageId"] = packageId;
        project.AdditionalProperties["ToolCommandName"] = commandName;
        project.AdditionalProperties["Version"] = "1.0.0-preview";
        project.SourceFiles["Program.cs"] = """
            System.Console.WriteLine("acquired-tool");
            System.Console.WriteLine("bypass=" + System.Environment.GetEnvironmentVariable("DOTNET_AGENT_DISPATCH_BYPASS"));
            System.Console.WriteLine("sdk=" + System.Environment.GetEnvironmentVariable("BUILDX_SDK_PATH"));
            System.Console.WriteLine("host=" + System.Environment.GetEnvironmentVariable("DOTNET_HOST_PATH"));
            System.Console.WriteLine("cwd=" + System.Environment.CurrentDirectory);
            foreach (string argument in args) System.Console.WriteLine(argument);
            return 37;
            """;
        var asset = TestAssetsManager.CreateTestProject(project, identifier: commandName + identifier);
        string feed = Directory.CreateDirectory(Path.Combine(asset.Path, "feed")).FullName;
        new DotnetPackCommand(Log).WithWorkingDirectory(Path.Combine(asset.Path, projectName))
            .WithEnvironmentVariable(AgentModeBuildxDispatcher.ModeVariable, "off")
            .Execute("-o", feed).Should().Pass();
        File.WriteAllText(Path.Combine(asset.Path, "NuGet.Config"), $"""
            <configuration>
              <packageSources>
                <clear />
                <add key="tools" value="{feed}" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="tools">
                  <package pattern="{packageId}" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """);
        return asset;
    }
}
