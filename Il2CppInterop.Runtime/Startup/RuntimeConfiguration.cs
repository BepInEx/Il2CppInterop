using AssetRipper.Primitives;

namespace Il2CppInterop.Runtime.Startup;

public record RuntimeConfiguration
{
    public required UnityVersion UnityVersion { get; init; }
    public required IDetourProvider DetourProvider { get; init; }
}
