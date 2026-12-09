// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.DotNet.Cli.Commands.Tool.Execute;
using Microsoft.DotNet.Cli.NuGetPackageDownloader;
using Microsoft.DotNet.Cli.ToolPackage;
using Microsoft.DotNet.Cli.Utils;
using Moq;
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
        downloader.Setup(d => d.GetNuGetVersion(
            It.IsAny<PackageLocation>(), It.IsAny<PackageId>(), It.IsAny<VerbosityOptions>(),
            It.IsAny<VersionRange>(), It.IsAny<RestoreActionConfig>()))
            .Throws(error);
        var command = new ToolExecuteCommand(
            Parser.Parse(["dnx", "Microsoft.DotNet.BuildX", "--prerelease"]),
            toolPackageDownloader: downloader.Object);

        Action execute = () => command.Execute(
            _ => Assert.Fail("A canceled acquisition must not launch the tool."),
            _ => throw new AssertFailedException("A canceled acquisition must not run the fallback."));

        execute.Should().Throw<Exception>().Which.Should().BeSameAs(error);
    }
}
