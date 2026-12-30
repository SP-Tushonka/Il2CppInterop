using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Il2CppInterop.Runtime.InteropTypes;
using Object = Il2CppSystem.Object;

namespace Il2CppInterop.Runtime.Runtime;

public static class Il2CppObjectPool
{
    internal static bool DisableCaching { get; set; }

    private static readonly ConcurrentDictionary<IntPtr, WeakReference<Il2CppObjectBase>> s_cache = new();

    // Wrappers that lost their slot or could not be cached while still alive, still counted when the engine unloads assets
    private static readonly ConcurrentDictionary<WeakReference<Il2CppObjectBase>, IntPtr> s_displaced = new();

    // Non-zero native class pointer per wrapper type, read once via reflection so Register does not compile an expression per type
    private static readonly ConcurrentDictionary<Type, IntPtr> s_wrapperClasses = new();

    // A finalizer can run after a newer wrapper took the slot, so it only removes the entry it put there
    internal static void Remove(IntPtr ptr, WeakReference<Il2CppObjectBase> entry)
    {
        if (!s_cache.TryRemove(KeyValuePair.Create(ptr, entry)))
            s_displaced.TryRemove(entry, out _);
    }

    /// <summary>
    ///     Give a new wrapper the object's slot unless a live wrapper holds it. Wrappers a mod creates with new are
    ///     pooled too, so a later lookup returns the same instance like Mono does
    /// </summary>
    /// <param name="wrapper">Wrapper that just took its GC handle</param>
    /// <param name="ptr">Object it wraps</param>
    internal static void Register(Il2CppObjectBase wrapper, IntPtr ptr)
    {
        // A struct box is made per call and has no identity to keep
        if (DisableCaching || wrapper is Il2CppSystem.ValueType)
            return;

        if (s_cache.TryGetValue(ptr, out var reference) && reference.TryGetTarget(out _))
            return;

        if (!CanCache(wrapper))
        {
            TrackUnpooled(wrapper, ptr);
            return;
        }

        var entry = new WeakReference<Il2CppObjectBase>(wrapper);
        s_cache[ptr] = entry;
        wrapper.poolEntry = entry;
    }

    /// <summary>
    ///     Add every object a live wrapper holds
    /// </summary>
    /// <param name="pointers">List to add the objects to</param>
    internal static void CollectLive(List<IntPtr> pointers)
    {
        foreach (var pair in s_cache)
        {
            if (pair.Value.TryGetTarget(out _))
                pointers.Add(pair.Key);
        }

        foreach (var pair in s_displaced)
        {
            if (pair.Key.TryGetTarget(out _))
                pointers.Add(pair.Value);
        }
    }

    public static T Get<T>(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return default;

        var ownClass = IL2CPP.il2cpp_object_get_class(ptr);
        if (RuntimeSpecificsStore.IsInjected(ownClass))
        {
            var monoObject = ClassInjectorBase.GetMonoObjectFromIl2CppPointer(ptr);
            if (monoObject is T monoObjectT) return monoObjectT;
        }

        if (DisableCaching) return Create<T>(ptr, ownClass, out _);

        if (s_cache.TryGetValue(ptr, out var reference) && reference.TryGetTarget(out var cachedObject))
        {
            if (cachedObject is T cachedObjectT) return cachedObjectT;
            var replacement = Create<T>(ptr, ownClass, out var mostDerived);
            // A class wrapper is worth more in the cache than an interface proxy of the same object
            if (!mostDerived && typeof(T).IsInterface)
            {
                TrackUnpooled(Unsafe.As<T, Il2CppObjectBase>(ref replacement), ptr);
                return replacement;
            }
            return Cache(ptr, ownClass, replacement, mostDerived);
        }

        var created = Create<T>(ptr, ownClass, out var createdMostDerived);
        return Cache(ptr, ownClass, created, createdMostDerived);
    }

    // Fast path for array wrappers that skips il2cpp_object_get_class on cache hits and Il2CppWrapperTypes.Resolve.
    // A Get overload would make every by name lookup of Get ambiguous, and Harmony support and the trampolines find it by name.
    internal static T GetOrCreate<T>(IntPtr ptr, Func<IntPtr, T> create) where T : Il2CppObjectBase
    {
        if (DisableCaching) return create(ptr);

        if (s_cache.TryGetValue(ptr, out var reference) && reference.TryGetTarget(out var cachedObject))
        {
            if (cachedObject is T cachedObjectT) return cachedObjectT;
        }

        var created = create(ptr);
        return created.poolEntry != null ? created : Cache(ptr, IL2CPP.il2cpp_object_get_class(ptr), created, false);
    }

    // The wrapper of the object's own class when the generated assemblies have one that fits T, so is and as see the
    // real type. T itself otherwise, which is the interface proxy when T is an interface.
    internal static T Create<T>(IntPtr ptr, IntPtr ownClass, out bool mostDerived)
    {
        var type = Il2CppWrapperTypes.Resolve(ownClass);
        mostDerived = type != null && type != typeof(T) && typeof(T).IsAssignableFrom(type);
        return mostDerived ? (T)(object)Il2CppWrapperTypes.Create(type!, ptr) : Il2CppObjectBase.InitializerStore<T>.Initializer(ptr);
    }

    private static T Cache<T>(IntPtr ptr, IntPtr ownClass, T newObj, bool mostDerived)
    {
        var il2CppObjectBase = Unsafe.As<T, Il2CppObjectBase>(ref newObj);

        // A wrapper registers itself when it takes its handle, an empty slot is filled then
        if (il2CppObjectBase.poolEntry != null)
            return newObj;

        if (!mostDerived && !CanCache<T>(ownClass))
        {
            TrackUnpooled(il2CppObjectBase, ptr);
            return newObj;
        }

        var entry = new WeakReference<Il2CppObjectBase>(il2CppObjectBase);
        if (s_cache.TryGetValue(ptr, out var displaced) && displaced.TryGetTarget(out _))
            s_displaced[displaced] = ptr;
        s_cache[ptr] = entry;
        il2CppObjectBase.poolEntry = entry;
        return newObj;
    }

    private static void TrackUnpooled(Il2CppObjectBase wrapper, IntPtr ptr)
    {
        if (wrapper.poolEntry != null)
            return;

        var entry = new WeakReference<Il2CppObjectBase>(wrapper);
        s_displaced[entry] = ptr;
        wrapper.poolEntry = entry;
    }

    // A detour on shared generic code can wrap an object in an unrelated class
    private static bool CanCache(Il2CppObjectBase wrapper)
    {
        var wrapperType = wrapper.GetType();
        if (wrapperType == typeof(Object) || wrapperType == typeof(Il2CppObjectBase))
            return true;

        var wrapperClass = WrapperClassOf(wrapperType);
        if (wrapperClass == IntPtr.Zero)
            return true;

        var ownClass = wrapper.ObjectClass;
        return wrapperClass == ownClass || IL2CPP.il2cpp_class_is_assignable_from(wrapperClass, ownClass);
    }

    private static bool CanCache<T>(IntPtr ownClass)
    {
        var wrapperClass = Il2CppClassPointerStore<T>.NativeClassPtr;
        return wrapperClass == IntPtr.Zero || wrapperClass == ownClass || IL2CPP.il2cpp_class_is_assignable_from(wrapperClass, ownClass);
    }

    private static IntPtr WrapperClassOf(Type wrapperType)
    {
        if (s_wrapperClasses.TryGetValue(wrapperType, out var wrapperClass))
            return wrapperClass;

        wrapperClass = (IntPtr)typeof(Il2CppClassPointerStore<>).MakeGenericType(wrapperType)
            .GetField(nameof(Il2CppClassPointerStore<int>.NativeClassPtr))!.GetValue(null)!;
        if (wrapperClass != IntPtr.Zero)
            s_wrapperClasses[wrapperType] = wrapperClass;
        return wrapperClass;
    }
}
