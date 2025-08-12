using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using EleCho.SharpHook;

#if NETCOREAPP
[assembly: SupportedOSPlatform("windows")]
#endif

Hook.Initialize();

Hook.ReplaceMethod(
    typeof(MyClass).GetConstructors().First(),
    typeof(MyClassHook).GetMethod(nameof(MyClassHook.HookCtor))!,
    typeof(MyClassHook).GetMethod(nameof(MyClassHook.OriginalCtor))!);

MyClass obj = new MyClass();

Console.WriteLine($"2 + 3 = {obj.Sum(2, 3)}");
Hook.ReplaceMethod(
    typeof(MyClass).GetMethod(nameof(MyClass.Sum))!, 
    typeof(MyClassHook).GetMethod(nameof(MyClassHook.HookSum))!, 
    typeof(MyClassHook).GetMethod(nameof(MyClassHook.OriginalSum))!);
Console.WriteLine($"2 + 3 = {obj.Sum(2, 3)}");

Hook.RestoreMethod(typeof(MyClass).GetConstructors().First());
Hook.RestoreMethod(typeof(MyClass).GetMethod(nameof(MyClass.Sum))!);

obj = new MyClass();
Console.WriteLine($"2 + 3 = {obj.Sum(2, 3)}");


public static class MyClassHook
{
    public static int OriginalSum(MyClass @this, int a, int b) => throw null!;

    public static int HookSum(MyClass @this, int a, int b)
    {
        return OriginalSum(@this, a, b) + a * b;
    }

    public static int OriginalCtor(MyClass @this) => throw null!;

    public static void HookCtor(MyClass @this)
    {
        Console.WriteLine("Hook Ctor");
    }
}

public class MyClass
{
    public MyClass()
    {
        Console.WriteLine("Original Ctor");
    }

    public int Sum(int a, int b)
    {
        return a + b;
    }
}