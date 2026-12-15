namespace Il2CppInterop.Common.Attributes;

// SPT addition. The game uses one copy of the code for this method and others, so a patch on it runs for all of them
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor, Inherited = false)]
public class SharedBodyAttribute : Attribute
{
    // Only the first few methods that share the code, and this method can be one of them. Count is the full number
    public readonly string[] Methods;

    public readonly int Count;

    public SharedBodyAttribute(string[] methods, int count)
    {
        Methods = methods;
        Count = count;
    }
}
