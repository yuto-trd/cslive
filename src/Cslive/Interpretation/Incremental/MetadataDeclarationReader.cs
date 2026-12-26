using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Cslive.Interpretation.Incremental;

/// <summary>
/// 参照アセンブリから宣言を取り出す。参照先のどの API が変わったのかを調べ、関係のない参照元を変換し直さずに済ませるために使う。
/// </summary>
internal sealed class MetadataDeclarationReader
{
    // null 許容の注釈は警告にしか影響しない。拡張メソッドの目印は、メソッド自身の宣言に表れる
    private static readonly HashSet<string> s_ignoredAttributes =
    [
        "System.Runtime.CompilerServices.NullableAttribute",
        "System.Runtime.CompilerServices.NullableContextAttribute",
        "System.Runtime.CompilerServices.ExtensionAttribute",
        "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
    ];

    private readonly MetadataReader _reader;
    private readonly SignatureNames _signatures = new();

    // 属性の型は、宣言の意味には影響しない。使っている型として数えないように分けておく
    private readonly SignatureNames _attributeNames = new();
    private readonly List<Declaration> _declarations = [];

    private MetadataDeclarationReader(MetadataReader reader) => _reader = reader;

    public static DeclarationSet Read(byte[] assembly)
    {
        using var file = new PEReader([.. assembly]);
        var reader = new MetadataDeclarationReader(file.GetMetadataReader());
        reader.ReadAssembly();
        HashSet<string> namespaces = [];
        foreach (TypeDefinitionHandle handle in reader._reader.TypeDefinitions)
        {
            reader.ReadType(handle);
            namespaces.Add(reader._reader.GetString(reader._reader.GetTypeDefinition(handle).Namespace));
        }

        reader._declarations.AddRange(namespaces.Where(x => x.Length > 0).SelectMany(Declaration.ForNamespace));
        return DeclarationSet.Merge(0, reader._declarations);
    }

    private void ReadAssembly()
    {
        // 名前とバージョン、ほかのアセンブリへの公開範囲
        AssemblyDefinition assembly = _reader.GetAssemblyDefinition();
        AssemblyName name = assembly.GetAssemblyName();
        IEnumerable<string> friends = GetAttributes(assembly.GetCustomAttributes()).Where(x => x.StartsWith("System.Runtime.CompilerServices.InternalsVisibleTo", StringComparison.Ordinal));
        IEnumerable<string> forwarded = _reader.ExportedTypes.Select(x => _reader.GetExportedType(x)).Select(x => $"{_reader.GetString(x.Namespace)}.{_reader.GetString(x.Name)}");
        Add("", "assembly", DeclarationKind.Global, [], [name.FullName, .. friends.Order(), .. forwarded]);
    }

    private void ReadType(TypeDefinitionHandle handle)
    {
        TypeDefinition type = _reader.GetTypeDefinition(handle);
        string path = GetTypeName(handle);
        string name = _reader.GetString(type.Name).Split('`')[0];
        if (name == "<Module>")
        {
            return;
        }

        if (path.Contains('<'))
        {
            // 拡張ブロックなど、ソースコードに名前を書けないもの
            Add(path, path, DeclarationKind.Global, [], [.. DescribeHeader(type), .. type.GetMethods().Select(x => DescribeMethod(_reader.GetMethodDefinition(x)))]);
            return;
        }

        // デリゲートの引数や戻り値、列挙型の基になる整数の型も、型の性質に含める
        bool isDelegate = !type.BaseType.IsNil && GetTypeName(type.BaseType) == "System.MulticastDelegate";
        bool IsInHeader(MethodDefinition method) => isDelegate || _reader.GetString(method.Name).Contains('<');
        MethodDefinition[] methods = [.. type.GetMethods().Select(_reader.GetMethodDefinition)];
        FieldDefinition[] fields = [.. type.GetFields().Select(_reader.GetFieldDefinition)];
        Add(path, path, DeclarationKind.Type, Names.ForType(name),
        [
            .. DescribeHeader(type),
            .. methods.Where(IsInHeader).Select(DescribeMethod),
            .. fields.Where(x => (x.Attributes & FieldAttributes.SpecialName) != 0).Select(DescribeField),
        ]);
        AddDerivation(type, path, name);

        // 抽象メンバーが増えると、その名前を書いていない派生型もコンパイルし直す必要がある
        bool isInterface = (type.Attributes & TypeAttributes.Interface) != 0;
        uint[] GetNames(MethodDefinition method, string methodName)
            => isInterface || (method.Attributes & MethodAttributes.Abstract) != 0 ? [.. Names.ForMember(methodName), Names.ForDerivation(name)] : Names.ForMember(methodName);

        foreach (MethodDefinition method in methods.Where(x => !IsInHeader(x)))
        {
            string methodName = _reader.GetString(method.Name);
            if (methodName == ".ctor")
            {
                Add(path, "()", DeclarationKind.Member, Names.ForConstructor(name), [DescribeMethod(method)]);
            }
            else if (methodName.StartsWith("op_", StringComparison.Ordinal))
            {
                Add(path, methodName, DeclarationKind.Type, Names.ForType(name), [DescribeMethod(method)]);
            }
            else
            {
                // get_Name や add_Changed は、プロパティやイベントの名前で使われる
                string used = (method.Attributes & MethodAttributes.SpecialName) != 0 && methodName.IndexOf('_') is > 0 and var index ? methodName[(index + 1)..] : methodName;
                bool isExtension = GetAttributes(method.GetCustomAttributes(), includesIgnored: true).Any(x => x.StartsWith("System.Runtime.CompilerServices.ExtensionAttribute", StringComparison.Ordinal));
                Add(path, used, isExtension ? DeclarationKind.Unowned : DeclarationKind.Member, GetNames(method, used[(used.LastIndexOf('.') + 1)..]), [DescribeMethod(method)]);
            }
        }

        foreach (FieldDefinition field in fields.Where(x => (x.Attributes & FieldAttributes.SpecialName) == 0))
        {
            string fieldName = _reader.GetString(field.Name);
            Add(path, fieldName, DeclarationKind.Member, Names.ForMember(fieldName), [DescribeField(field)]);
        }

        foreach (PropertyDefinitionHandle propertyHandle in type.GetProperties())
        {
            PropertyDefinition property = _reader.GetPropertyDefinition(propertyHandle);
            string propertyName = _reader.GetString(property.Name);
            MethodSignature<string> signature = property.DecodeSignature(_signatures, null);
            Add(
                path,
                propertyName,
                DeclarationKind.Member,
                signature.ParameterTypes.IsEmpty ? Names.ForMember(propertyName[(propertyName.LastIndexOf('.') + 1)..]) : Names.ForIndexer(),
                [$"{property.Attributes} {signature.ReturnType} ({string.Join(',', signature.ParameterTypes)}) {string.Join(' ', GetAttributes(property.GetCustomAttributes()))}"]);
        }

        foreach (EventDefinitionHandle eventHandle in type.GetEvents())
        {
            EventDefinition definition = _reader.GetEventDefinition(eventHandle);
            string eventName = _reader.GetString(definition.Name);
            Add(path, eventName, DeclarationKind.Member, Names.ForMember(eventName), [$"{GetTypeName(definition.Type)} {string.Join(' ', GetAttributes(definition.GetCustomAttributes()))}"]);
        }
    }

    /// <summary>基底型に抽象メンバーが増えたことを、派生型の派生型までたどれるようにする。</summary>
    private void AddDerivation(TypeDefinition type, string path, string name)
    {
        IEnumerable<EntityHandle> bases = type.GetInterfaceImplementations().Select(x => _reader.GetInterfaceImplementation(x).Interface);
        uint[] names = [.. (type.BaseType.IsNil ? bases : bases.Prepend(type.BaseType)).Select(x => Names.ForDerivation(GetSimpleName(_attributeNames.GetName(_reader, x))))];
        _declarations.Add(new Declaration(path, $"{path}|:", DeclarationKind.Member, 0, [Names.ForDerivation(name)], [], names));
    }

    private IEnumerable<string> DescribeHeader(TypeDefinition type)
    {
        // 初期化のタイミングを表す目印は、静的フィールドの増減で変わるが、使う側のコードには影響しない
        yield return $"{type.Attributes & ~TypeAttributes.BeforeFieldInit} {(type.BaseType.IsNil ? "" : GetTypeName(type.BaseType))}";
        foreach (InterfaceImplementationHandle handle in type.GetInterfaceImplementations())
        {
            yield return GetTypeName(_reader.GetInterfaceImplementation(handle).Interface);
        }

        yield return DescribeTypeParameters(type.GetGenericParameters());
        foreach (string attribute in GetAttributes(type.GetCustomAttributes()))
        {
            yield return attribute;
        }

        TypeLayout layout = type.GetLayout();
        yield return $"{layout.Size} {layout.PackingSize}";
    }

    private string DescribeField(FieldDefinition field)
        => $"{field.Attributes} {field.DecodeSignature(_signatures, null)} {_reader.GetString(field.Name)} {DescribeConstant(field.GetDefaultValue())} {string.Join(' ', GetAttributes(field.GetCustomAttributes()))}";

    private string DescribeMethod(MethodDefinition method)
    {
        MethodSignature<string> signature = method.DecodeSignature(_signatures, null);
        var builder = new StringBuilder($"{method.Attributes} {signature.Header.Attributes} {signature.ReturnType} ({string.Join(',', signature.ParameterTypes)}) ");
        builder.Append(DescribeTypeParameters(method.GetGenericParameters())).AppendJoin(' ', GetAttributes(method.GetCustomAttributes()));
        foreach (ParameterHandle handle in method.GetParameters())
        {
            Parameter parameter = _reader.GetParameter(handle);
            builder.Append($"{parameter.SequenceNumber} {parameter.Attributes} {_reader.GetString(parameter.Name)} {DescribeConstant(parameter.GetDefaultValue())} ")
                .AppendJoin(' ', GetAttributes(parameter.GetCustomAttributes()));
        }

        return builder.ToString();
    }

    private string DescribeTypeParameters(GenericParameterHandleCollection handles)
    {
        var builder = new StringBuilder();
        foreach (GenericParameterHandle handle in handles)
        {
            GenericParameter parameter = _reader.GetGenericParameter(handle);
            builder.Append($"{parameter.Index} {parameter.Attributes} ").AppendJoin(' ', GetAttributes(parameter.GetCustomAttributes()));
            foreach (GenericParameterConstraintHandle constraint in parameter.GetConstraints())
            {
                builder.Append(GetTypeName(_reader.GetGenericParameterConstraint(constraint).Type)).Append(' ');
            }
        }

        return builder.ToString();
    }

    private string DescribeConstant(ConstantHandle handle)
    {
        if (handle.IsNil)
        {
            return "";
        }

        Constant constant = _reader.GetConstant(handle);
        return $"{constant.TypeCode}={Convert.ToHexString(_reader.GetBlobBytes(constant.Value))}";
    }

    private IEnumerable<string> GetAttributes(CustomAttributeHandleCollection handles, bool includesIgnored = false)
    {
        foreach (CustomAttributeHandle handle in handles)
        {
            CustomAttribute attribute = _reader.GetCustomAttribute(handle);
            string name = _attributeNames.GetName(_reader, attribute.Constructor.Kind == HandleKind.MethodDefinition
                ? _reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType()
                : _reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent);
            if (includesIgnored || !s_ignoredAttributes.Contains(name))
            {
                yield return $"{name}={Convert.ToHexString(_reader.GetBlobBytes(attribute.Value))}";
            }
        }
    }

    private string GetTypeName(EntityHandle handle) => _signatures.GetName(_reader, handle);

    private void Add(string owner, string name, DeclarationKind kind, uint[] names, IEnumerable<string> content)
    {
        uint hash = Names.Hash(string.Join('\n', content));
        _declarations.Add(new Declaration(owner, name == owner ? name : $"{owner}|{name}", kind, hash, names, [.. _signatures.Used], []));
        _signatures.Used.Clear();
    }

    /// <summary>`A.B+Name`1&lt;C&gt;` から `Name` を取り出す。</summary>
    private static string GetSimpleName(string typeName)
    {
        string name = typeName.Split('<')[0].Split('`')[0];
        return name[(name.LastIndexOfAny(['.', '+']) + 1)..];
    }

    /// <summary>シグネチャを、アセンブリごとに変わる番号を含まない文字列にする。</summary>
    private sealed class SignatureNames : ISignatureTypeProvider<string, object?>
    {
        /// <summary>これまでに現れた型の名前。</summary>
        public HashSet<uint> Used { get; } = [];

        public string GetName(MetadataReader reader, EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeDefinition => GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
            HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
            HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, null),
            _ => throw new BadImageFormatException(handle.Kind.ToString()),
        };

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            TypeDefinition type = reader.GetTypeDefinition(handle);
            string name = AddUsed(reader.GetString(type.Name));
            return type.GetDeclaringType() is { IsNil: false } outer ? $"{GetTypeFromDefinition(reader, outer, 0)}+{name}"
                : type.Namespace.IsNil ? name : $"{reader.GetString(type.Namespace)}.{name}";
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            TypeReference type = reader.GetTypeReference(handle);
            string name = AddUsed(reader.GetString(type.Name));
            return type.ResolutionScope.Kind == HandleKind.TypeReference ? $"{GetTypeFromReference(reader, (TypeReferenceHandle)type.ResolutionScope, 0)}+{name}"
                : type.Namespace.IsNil ? name : $"{reader.GetString(type.Namespace)}.{name}";
        }

        public string GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind)
            => reader.GetTypeSpecification(handle).DecodeSignature(this, context);

        public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{shape.Rank}]";

        public string GetByReferenceType(string elementType) => $"{elementType}&";

        public string GetFunctionPointerType(MethodSignature<string> signature)
            => $"{signature.Header.Attributes} {signature.Header.CallingConvention} {signature.ReturnType}*({string.Join(',', signature.ParameterTypes)})";

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(',', typeArguments)}>";

        public string GetGenericMethodParameter(object? context, int index) => $"!!{index}";

        public string GetGenericTypeParameter(object? context, int index) => $"!{index}";

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => $"{unmodifiedType} {(isRequired ? "modreq" : "modopt")}({modifier})";

        public string GetPinnedType(string elementType) => elementType;

        public string GetPointerType(string elementType) => $"{elementType}*";

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetSZArrayType(string elementType) => $"{elementType}[]";

        private string AddUsed(string name)
        {
            int arity = name.IndexOf('`');
            Used.Add(Names.Hash(arity < 0 ? name : name.AsSpan(0, arity)));
            return name;
        }
    }
}
