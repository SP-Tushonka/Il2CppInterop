using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Microsoft.Extensions.Logging;

namespace Il2CppInterop.Runtime.Injection;

internal class MirroredAttributes(string owner, Il2CppMirroredAttribute[] mirrors)
{
    private readonly object _lock = new();
    private IntPtr[]? _objects;

    public static Il2CppMirroredAttribute[] Of(MemberInfo member) =>
        (Il2CppMirroredAttribute[])Attribute.GetCustomAttributes(member, typeof(Il2CppMirroredAttribute), false);

    public IntPtr Find(IntPtr attributeClass)
    {
        try
        {
            foreach (var attribute in Materialize())
            {
                if (Matches(attribute, attributeClass))
                    return attribute;
            }
        }
        catch (Exception exception)
        {
            Logger.Instance.LogError("Could not search the il2cpp attributes of {Owner}: {Exception}", owner, exception);
        }

        return IntPtr.Zero;
    }

    public IntPtr List(IntPtr attributeClass)
    {
        try
        {
            var matches = Array.FindAll(Materialize(), attribute => attributeClass == IntPtr.Zero || Matches(attribute, attributeClass));
            var array = new Il2CppReferenceArray<Il2CppSystem.Object>(matches.Length);
            for (var i = 0; i < matches.Length; i++)
                array[i] = new Il2CppSystem.Object(matches[i]);
            return array.Pointer;
        }
        catch (Exception exception)
        {
            Logger.Instance.LogError("Could not list the il2cpp attributes of {Owner}: {Exception}", owner, exception);
            return IntPtr.Zero;
        }
    }

    private static bool Matches(IntPtr attribute, IntPtr attributeClass) =>
        IL2CPP.il2cpp_class_is_assignable_from(attributeClass, IL2CPP.il2cpp_object_get_class(attribute));

    // Runs on first use. While the class is being registered, the classes its attributes name may not be injected yet
    private IntPtr[] Materialize()
    {
        var objects = Volatile.Read(ref _objects);
        if (objects != null)
            return objects;

        lock (_lock)
        {
            if (_objects != null)
                return _objects;

            var created = new List<IntPtr>();
            foreach (var mirror in mirrors)
            {
                try
                {
                    var pointer = mirror.CreateIl2CppAttribute().Pointer;
                    IL2CPP.il2cpp_gchandle_new(pointer, false);
                    created.Add(pointer);
                }
                catch (Exception exception)
                {
                    Logger.Instance.LogError("Could not create {Attribute} for {Owner}: {Exception}", mirror.Il2CppAttributeType, owner, exception);
                }
            }

            objects = created.ToArray();
            Volatile.Write(ref _objects, objects);
            return objects;
        }
    }
}
