using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Common;
using Il2CppInterop.Common.Attributes;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.HarmonySupport;

// The interop assemblies hold methods the game does not have, such as the overloads that take a System.Action. Harmony
// patches one without an error, and then the patch never runs because the game only calls its own method.
internal static class PluginOnlyMethodCheck
{
    private const BindingFlags AllMethods =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    public static void Report(MethodBase original)
    {
        if (original.IsDefined(typeof(UnstrippedAttribute), false))
        {
            Logger.Instance.LogWarning(
                "{Method} was stripped from the game and added back for plugins. The game never calls it, so a patch on it only runs when a plugin calls it",
                original.FullDescription());
            return;
        }

        var gameMethods = FindGameMethods(original);
        if (gameMethods.Count == 0)
        {
            Logger.Instance.LogWarning(
                "{Method} was added for plugins. The game never calls it, so a patch on it only runs when a plugin calls it",
                original.FullDescription());
            return;
        }

        Logger.Instance.LogWarning(
            "{Method} is an overload that was added for plugins. The game never calls it, so a patch on it only runs when a plugin calls it. Patch {GameMethods} instead",
            original.FullDescription(), string.Join(" or ", gameMethods.Select(method => method.FullDescription())));
    }

    // An added overload keeps the parameter names of the game method it forwards to
    private static List<MethodBase> FindGameMethods(MethodBase original)
    {
        if (original.IsConstructor || original.DeclaringType == null)
            return [];

        var names = original.GetParameters().Select(parameter => parameter.Name).ToArray();
        return original.DeclaringType.GetMethods(AllMethods)
            .Where(method => method.Name == original.Name && method != original &&
                             method.GetParameters().Select(parameter => parameter.Name).SequenceEqual(names) && IsGameMethod(method))
            .ToList<MethodBase>();
    }

    private static bool IsGameMethod(MethodBase method)
    {
        return method.GetMethodBody() != null && Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method) != null;
    }
}
