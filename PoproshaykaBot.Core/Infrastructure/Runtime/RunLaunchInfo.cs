using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PoproshaykaBot.Core.Infrastructure.Runtime;

public sealed record RunLaunchInfo(string? ExecutableName, Architecture Architecture, string ProfileId, bool AfterUpdate)
{
    public static RunLaunchInfo Capture(string profileDirectory, bool afterUpdate)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileDirectory));
        if (OperatingSystem.IsWindows())
        {
            path = path.ToUpperInvariant();
        }

        return new RunLaunchInfo(
            Path.GetFileName(Environment.ProcessPath),
            RuntimeInformation.ProcessArchitecture,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path))),
            afterUpdate);
    }
}
