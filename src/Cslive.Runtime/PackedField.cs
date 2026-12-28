using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;

namespace Cslive.Runtime;

/// <summary>
/// Pack や FieldOffset の指定で、境界に揃っていないかもしれないフィールドの読み書き。
/// リフレクションは Volatile で読み書きするので、arm64 では揃っていない値に触れるとプロセスごと落ちる。
/// コンパイルしたコードと同じ、通常の読み書きをするメソッドを作って使う。
/// </summary>
[StackTraceHidden]
internal sealed class PackedField(FieldInfo field)
{
    private Func<object, object>? _read;
    private Action<object, object>? _write;

    /// <summary>リフレクションでは安全に読み書きできないかもしれないフィールドなら作る。</summary>
    public static PackedField? Create(FieldInfo field)
    {
        // プリミティブ以外の値型は、リフレクションもまとめてコピーするだけなので揃っていなくてよい
        if (field.IsStatic || !(field.FieldType.IsPrimitive || field.FieldType.IsEnum)
            || field.DeclaringType!.IsAutoLayout || field.DeclaringType.StructLayoutAttribute is not { } layout)
        {
            return null;
        }

        int size = GetSize(field.FieldType);
        bool isAligned = layout.Value == LayoutKind.Explicit
            ? field.GetCustomAttribute<FieldOffsetAttribute>() is not { } offset || offset.Value % size == 0
            : layout.Pack >= size;
        return isAligned ? null : new PackedField(field);
    }

    public object Read(object owner) => (_read ??= CreateRead())(owner);

    public void Write(object owner, object value) => (_write ??= CreateWrite())(owner, value);

    private static int GetSize(Type type) => Type.GetTypeCode(type) switch
    {
        TypeCode.Boolean or TypeCode.SByte or TypeCode.Byte => 1,
        TypeCode.Char or TypeCode.Int16 or TypeCode.UInt16 => 2,
        TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Single => 4,
        TypeCode.Object => IntPtr.Size,
        _ => 8,
    };

    private Func<object, object> CreateRead()
    {
        DynamicMethod method = Create("read", typeof(object), [typeof(object)]);
        ILGenerator il = method.GetILGenerator();
        EmitOwner(il);
        il.Emit(OpCodes.Ldfld, field);
        il.Emit(OpCodes.Box, field.FieldType);
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<Func<object, object>>();
    }

    private Action<object, object> CreateWrite()
    {
        DynamicMethod method = Create("write", typeof(void), [typeof(object), typeof(object)]);
        ILGenerator il = method.GetILGenerator();
        EmitOwner(il);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Unbox_Any, field.FieldType);
        il.Emit(OpCodes.Stfld, field);
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<Action<object, object>>();
    }

    private static DynamicMethod Create(string name, Type returnType, Type[] parameters)
        => new(Emitter.InternalPrefix + name, returnType, parameters, typeof(PackedField).Module, skipVisibility: true);

    private void EmitOwner(ILGenerator il)
    {
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(field.DeclaringType!.IsValueType ? OpCodes.Unbox : OpCodes.Castclass, field.DeclaringType);
    }
}
