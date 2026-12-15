using System;

namespace Il2CppInterop.Runtime.Attributes;

/// <summary>
///     Gives a field of an injected class another name in the game, where it also becomes public
/// </summary>
/// <param name="name">Name the game sees</param>
[AttributeUsage(AttributeTargets.Field)]
public sealed class Il2CppFieldNameAttribute(string name) : Attribute
{
    /// <summary>
    ///     Name the game sees
    /// </summary>
    public string Name { get; } = name;
}
