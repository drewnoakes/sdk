// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using Microsoft.DotNet.Cli.Extensions;

namespace Microsoft.DotNet.Cli.Commands.Tool.Execute;

internal static class ToolCommandAliases
{
    internal static string? GetPackageId(string? commandName) => commandName switch
    {
        "buildx" => "Microsoft.DotNet.BuildX",
        "testx" => "Microsoft.DotNet.TestX",
        _ => null,
    };

    internal static bool IsPackageAlias(ParseResult parseResult)
        => GetPackageId(parseResult.GetValue(Parser.RootCommand.DotnetSubCommand)) is not null;

    internal static ParseResult? TryParseAsToolExecute(ParseResult parseResult, string[] args)
    {
        if (GetPackageId(parseResult.GetValue(Parser.RootCommand.DotnetSubCommand)) is not { } packageId)
        {
            return null;
        }

        return Parser.Parse(["dnx", packageId, "--prerelease", "--", .. parseResult.GetSubArgumentsWithResponseFiles(args)]);
    }
}
