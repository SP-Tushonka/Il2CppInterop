using System;
using Il2CppInterop.Common.Host;
using Il2CppInterop.Common.XrefScans;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.XrefScans;
using FullUnityVersion = AssetRipper.Primitives.UnityVersion;
using UnityVersionType = AssetRipper.Primitives.UnityVersionType;

namespace Il2CppInterop.Runtime.Startup;

public record RuntimeConfiguration
{
    public Version UnityVersion { get; init; }

    /// <summary>
    ///     The Unity version with its release type and number. When unset, <see cref="UnityVersion"/> counts as a final
    ///     release
    /// </summary>
    public FullUnityVersion FullUnityVersion { get; init; }

    public IDetourProvider DetourProvider { get; init; }
}

public sealed class Il2CppInteropRuntime : BaseHost
{
    private Il2CppInteropRuntime()
    {
    }

    public static Il2CppInteropRuntime Instance => GetInstance<Il2CppInteropRuntime>();

    public Version UnityVersion { get; private init; }

    /// <summary>
    ///     The Unity version with its release type and number
    /// </summary>
    public FullUnityVersion FullUnityVersion { get; private init; }

    public IDetourProvider DetourProvider { get; private init; }

    public static Il2CppInteropRuntime Create(RuntimeConfiguration configuration)
    {
        var full = configuration.FullUnityVersion;
        var version = configuration.UnityVersion;

        // Hosts built before the full version existed pass only the numbers. Left at the default release type they
        // would read as an alpha and fall below the beta that introduced their layout.
        if (full.Equals(default(FullUnityVersion)) && version != null)
            full = new FullUnityVersion((ushort)version.Major, (ushort)version.Minor, (ushort)Math.Max(version.Build, 0), UnityVersionType.Final, 0);

        var res = new Il2CppInteropRuntime
        {
            UnityVersion = version ?? new Version(full.Major, full.Minor, full.Build),
            FullUnityVersion = full,
            DetourProvider = configuration.DetourProvider
        };
        SetInstance(res);
        res.AddXrefScanner<Il2CppInteropRuntime, XrefScanImpl>();
        return res;
    }

    public override void Start()
    {
        UnityVersionHandler.RecalculateHandlers();
        base.Start();
        ManagedReferenceRoots.Install();
    }
}
