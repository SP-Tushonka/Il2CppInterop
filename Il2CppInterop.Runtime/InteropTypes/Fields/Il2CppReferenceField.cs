using System;
using Il2CppInterop.Runtime.Runtime;

namespace Il2CppInterop.Runtime.InteropTypes.Fields;

public unsafe class Il2CppReferenceField<TRefObj> where TRefObj : class
{
    private readonly int _fieldOffset;
    private readonly Il2CppObjectBase _obj;

    internal Il2CppReferenceField(Il2CppObjectBase obj, string fieldName)
    {
        _obj = obj;
        _fieldOffset = (int)IL2CPP.il2cpp_field_get_offset(IL2CPP.GetIl2CppField(obj.ObjectClass, fieldName));
    }

    public TRefObj Value
    {
        get => Get();
        set => Set(value);
    }

    public TRefObj? Get()
    {
        var ptr = *GetPointerToData();
        return ptr == IntPtr.Zero ? null : Il2CppObjectPool.Get<TRefObj>(ptr);
    }

    public void Set(TRefObj value)
    {
        IL2CPP.WriteReference(IL2CPP.Il2CppObjectBaseToPtrNotNull(_obj), (IntPtr)GetPointerToData(),
            IL2CPP.Il2CppObjectBaseToPtr(IL2CPP.InterfaceToObjectBase(value)));
    }

    public static implicit operator TRefObj(Il2CppReferenceField<TRefObj> _this)
    {
        return _this.Get();
    }

    public static implicit operator Il2CppReferenceField<TRefObj>(TRefObj _)
    {
        throw null;
    }

    private IntPtr* GetPointerToData()
    {
        return (IntPtr*)(IL2CPP.Il2CppObjectBaseToPtrNotNull(_obj) + _fieldOffset);
    }
}
