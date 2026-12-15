namespace Il2CppInterop.Common.Attributes;

// SPT addition. This property is a plain field in the game, so the game never runs a patch on its getter or setter
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public class FieldAccessorAttribute : Attribute;
