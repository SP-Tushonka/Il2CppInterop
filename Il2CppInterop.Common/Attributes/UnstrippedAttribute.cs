namespace Il2CppInterop.Common.Attributes;

// SPT addition. Unity left this method out of the game and it was added back for mods, so the game never runs a patch on it
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor, Inherited = false)]
public class UnstrippedAttribute : Attribute
{
    // True when the code could not be added back and every call throws
    public readonly bool Throws;

    public UnstrippedAttribute(bool throws)
    {
        Throws = throws;
    }
}
