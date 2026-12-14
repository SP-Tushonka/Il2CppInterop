using System;
using Il2CppInterop.Runtime.InteropTypes;

namespace Il2CppInterop.Runtime.Attributes;

/// <summary>
///     Applies an il2cpp attribute to an injected class or one of its injected fields, so game code and the engine find
///     it there
/// </summary>
/// <param name="constructorArguments">Arguments for the il2cpp constructor, a System.Type is converted to its il2cpp type</param>
/// <typeparam name="T">Generated wrapper of the il2cpp attribute class</typeparam>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Field, AllowMultiple = true, Inherited = false)]
public sealed class Il2CppAttribute<T>(params object?[] constructorArguments) : Il2CppMirroredAttribute(typeof(T), constructorArguments)
    where T : Il2CppObjectBase;
