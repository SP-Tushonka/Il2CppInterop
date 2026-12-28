using AsmResolver.DotNet;
using Il2CppInterop.Generator.Contexts;

namespace Il2CppInterop.Generator.Utils;

// Unity builds objects like GraphicsBuffer from an engine pointer with a (IntPtr) constructor. A wrapper's constructor
// with that signature takes an il2cpp object instead, and reading an engine pointer as one crashes the game.
internal static class UnstripEnginePointers
{
    // Holds the body of a stripped constructor, since the wrapper cannot have it as a constructor
    public const string InitializerName = "InitializeFromEnginePointer";

    public static bool IsPointerConstructor(IMethodDescriptor method)
    {
        return method.Name == ".ctor" && method.Signature is { ParameterTypes: [{ FullName: "System.IntPtr" }] };
    }

    // The contexts leave this constructor out because the wrapper has its own, so it's looked up in the game's class
    public static bool IsInGame(TypeRewriteContext context)
    {
        return context.OriginalType?.Methods.Any(IsPointerConstructor) == true;
    }

    public static MethodDefinition? FindInitializer(TypeRewriteContext context)
    {
        return context.NewType.Methods.FirstOrDefault(method => method.Name == InitializerName && method.Signature is { HasThis: true, ParameterTypes: [{ FullName: "System.IntPtr" }] });
    }
}
