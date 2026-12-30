using Aronia.DevTools.Core;

namespace Aronia.DevTools.Host;

/// <summary>Reads what <c>aronia doctor</c> answered.</summary>
internal static class SetupCheck
{
    public static SetupReport Read(CliAnswer answer) => throw new DevToolsException(Failure.Unexpected, "Reading the setup check isn't there yet.");
}
