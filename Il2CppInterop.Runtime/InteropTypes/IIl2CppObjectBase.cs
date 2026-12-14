using System;

namespace Il2CppInterop.Runtime.InteropTypes;

// Every generated il2cpp interface extends this, so interface typed values keep the pointer and cast members.
// Only blittable structs run the default bodies, on a new box each time.
public interface IIl2CppObjectBase
{
    IntPtr Pointer => IL2CPP.InterfaceToObjectBase(this)!.Pointer;
    IntPtr ObjectClass => IL2CPP.InterfaceToObjectBase(this)!.ObjectClass;
    bool WasCollected => false;
    T Cast<T>() where T : class => IL2CPP.InterfaceToObjectBase(this)!.Cast<T>();
    T? TryCast<T>() where T : class => IL2CPP.InterfaceToObjectBase(this)!.TryCast<T>();

    /// <summary>
    ///     Get a copy of the struct behind this interface. Throws when the object is something else
    /// </summary>
    /// <returns>Copy of the struct</returns>
    T Unbox<T>() where T : unmanaged => IL2CPP.InterfaceToObjectBase(this)!.Unbox<T>();

    /// <summary>
    ///     Get a copy of the struct behind this interface when it is exactly the requested struct
    /// </summary>
    /// <param name="value">Copy of the struct, the default value when the object is something else</param>
    /// <returns>True when the object is a T</returns>
    bool TryUnbox<T>(out T value) where T : unmanaged => IL2CPP.InterfaceToObjectBase(this)!.TryUnbox(out value);
}
