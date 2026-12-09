using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.MethodInfo;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.HarmonySupport;

// il2cpp folds methods with identical code into one native body, and a detour on that body receives the calls of
// every method sharing it, with their own arguments and callers expecting their own results.
internal static unsafe class SharedBodyCheck
{
    private static readonly Lock Lock = new();
    private static Dictionary<IntPtr, int> _bodyCounts;

    // Null when the body belongs to one method only
    public static List<IntPtr> FindSharers(IntPtr methodPointer)
    {
        if (methodPointer == IntPtr.Zero) return null;

        int count;
        lock (Lock)
        {
            _bodyCounts ??= CountBodies();
            _bodyCounts.TryGetValue(methodPointer, out count);
        }

        return count <= 1 ? null : AllMethods().Where(method => BodyOf(method) == methodPointer).ToList();
    }

    public static void Report(MethodBase original, string patches, List<IntPtr> sharers, bool guarded)
    {
        var examples = string.Join(", ", sharers.Take(5).Select(Name));
        if (guarded)
        {
            Logger.Instance.LogWarning(
                "{Method}, patched by {Patches}, shares its native body with {Count} other methods, the body belongs to {Examples}. Their calls skip the patch when an argument does not fit its parameter types and reach it otherwise. Patch a method with its own body instead",
                original.FullDescription(), patches, sharers.Count - 1, examples);
            return;
        }

        Logger.Instance.LogWarning(
            "{Method}, patched by {Patches}, shares its native body with {Count} other methods and the detour runs for all of them, the body belongs to {Examples}. Patch a method with its own body instead",
            original.FullDescription(), patches, sharers.Count - 1, examples);
    }

    private static Dictionary<IntPtr, int> CountBodies()
    {
        var counts = new Dictionary<IntPtr, int>();
        foreach (var method in AllMethods())
        {
            var pointer = BodyOf(method);
            if (pointer == IntPtr.Zero) continue;
            counts.TryGetValue(pointer, out var count);
            counts[pointer] = count + 1;
        }

        return counts;
    }

    private static string Name(IntPtr method) =>
        $"{IL2CPP.il2cpp_class_get_name_(IL2CPP.il2cpp_method_get_class(method))}.{IL2CPP.il2cpp_method_get_name_(method)}";

    private static IntPtr BodyOf(IntPtr method) => UnityVersionHandler.Wrap((Il2CppMethodInfo*)method).MethodPointer;

    private static IEnumerable<IntPtr> AllMethods()
    {
        foreach (var image in IL2CPP.GetIl2CppImages())
        {
            var classCount = IL2CPP.il2cpp_image_get_class_count(image);
            for (uint i = 0; i < classCount; i++)
            {
                var klass = IL2CPP.il2cpp_image_get_class(image, i);
                if (klass == IntPtr.Zero) continue;

                var iter = IntPtr.Zero;
                IntPtr method;
                while ((method = IL2CPP.il2cpp_class_get_methods(klass, ref iter)) != IntPtr.Zero)
                    yield return method;
            }
        }
    }
}
