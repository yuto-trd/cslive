using System.Collections.Immutable;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cslive.Compilation;

/// <summary>
/// ソースジェネレーターが、メソッドの本体の中にある呼び出しなどを探すものかどうかを、アセンブリの中身から見分ける。
/// 同じアセンブリには警告を出すためのアナライザーも入っていることが多いので、ジェネレーターから使われる型だけをたどる。
/// 属性の引数を読むためや、コードを組み立てるために、本体に現れる構文を扱うことも多い。
/// ソース全体や本体をたどる手段も使っている場合だけを、本体を調べるものとみなす。
/// </summary>
internal static class GeneratorInspector
{
    // 属性の引数にも書けるので、調べていても本体を見ているとは限らない構文
    private static readonly HashSet<string> s_constantSyntax =
    [
        "TypeOfExpressionSyntax", "LiteralExpressionSyntax", "CastExpressionSyntax", "DefaultExpressionSyntax", "ParenthesizedExpressionSyntax",
        "PrefixUnaryExpressionSyntax", "BinaryExpressionSyntax", "ArrayCreationExpressionSyntax", "ImplicitArrayCreationExpressionSyntax",
        "InitializerExpressionSyntax", "CollectionExpressionSyntax", "ExpressionSyntax", "EmptyStatementSyntax", "GlobalStatementSyntax",
    ];

    // 属性の付いた宣言 (ForAttributeWithMetadataName) やシンボルを経由せずに、ソースの構文を手に入れる手段
    private static readonly HashSet<string> s_traversals =
    [
        "CreateSyntaxProvider", "RegisterForSyntaxNotifications", "get_SyntaxTrees", "get_SyntaxTree", "GetRoot", "GetRootAsync", "TryGetRoot", "GetCompilationUnitRoot",
        "get_DeclaringSyntaxReferences", "DescendantNodes", "DescendantNodesAndSelf", "DescendantNodesAndTokens", "DescendantNodesAndTokensAndSelf", "ChildNodes",
        "get_Body", "get_ExpressionBody", "GetText", "GetTextAsync",
    ];

    private static readonly OpCode?[] s_opCodes = new OpCode?[0x200];

    static GeneratorInspector()
    {
        foreach (System.Reflection.FieldInfo field in typeof(OpCodes).GetFields())
        {
            var code = (OpCode)field.GetValue(null)!;
            s_opCodes[(code.Size == 2 ? 0x100 : 0) + (code.Value & 0xFF)] = code;
        }
    }

    /// <param name="path">ジェネレーターのアセンブリ。</param>
    /// <param name="typeName">ジェネレーターのクラス。</param>
    /// <returns>調べないと言い切れなければ、その理由。</returns>
    public static string? FindBodyAccess(string path, string typeName)
    {
        var modules = new Dictionary<string, Module?>(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<(string Path, string Type)>([(path, typeName)]);
        var visited = new HashSet<(string, string)>();
        string? access = null;
        string? traversal = null;
        try
        {
            while (pending.TryDequeue(out (string Path, string Type) item))
            {
                if (!visited.Add(item))
                {
                    continue;
                }

                if (!modules.TryGetValue(item.Path, out Module? module))
                {
                    modules[item.Path] = module = File.Exists(item.Path) ? new Module(item.Path) : null;
                }

                // 中身を確かめられない補助ライブラリを使っている
                if (module is null)
                {
                    return $"{Path.GetFileName(item.Path)} not found";
                }

                if (!module.TryVisit(item.Type, pending, out string? foundAccess, out string? foundTraversal))
                {
                    return $"{item.Type} could not be read";
                }

                (access, traversal) = (access ?? foundAccess, traversal ?? foundTraversal);
                if (access is not null && traversal is not null)
                {
                    return $"{access}, {traversal}";
                }
            }

            return null;
        }
        catch (BadImageFormatException e)
        {
            return e.Message;
        }
        finally
        {
            foreach (Module? module in modules.Values)
            {
                module?.Dispose();
            }
        }
    }

    private sealed class Module : IDisposable
    {
        private readonly string _path;
        private readonly PEReader _pe;
        private readonly MetadataReader _reader;
        private readonly Dictionary<string, TypeDefinitionHandle> _types = new(StringComparer.Ordinal);
        private string _location = "";
        private string? _access;
        private string? _traversal;

        public Module(string path)
        {
            _path = path;
            _pe = new PEReader(File.OpenRead(path));
            _reader = _pe.GetMetadataReader();
            foreach (TypeDefinitionHandle handle in _reader.TypeDefinitions)
            {
                _types[GetName(handle)] = handle;
            }
        }

        public void Dispose() => _pe.Dispose();

        /// <summary>型の中のすべてのメソッドを調べ、そこから使われる型を加える。</summary>
        /// <param name="access">本体に現れる構文を調べる処理。</param>
        /// <param name="traversal">ソースの構文をたどる処理。</param>
        public bool TryVisit(string typeName, Queue<(string Path, string Type)> pending, out string? access, out string? traversal)
        {
            (_access, _traversal) = (null, null);
            bool succeeded = _types.TryGetValue(typeName, out TypeDefinitionHandle handle);
            if (succeeded)
            {
                TypeDefinition type = _reader.GetTypeDefinition(handle);
                if (!type.BaseType.IsNil)
                {
                    AddType(type.BaseType, pending);

                    // 構文木を順にたどるクラスの派生型
                    if (TryGetReference(type.BaseType, out _, out string baseName) && baseName.StartsWith("CSharpSyntax", StringComparison.Ordinal))
                    {
                        _traversal = $"{baseName} in {typeName}";
                    }
                }

                foreach (MethodDefinition method in type.GetMethods().Select(_reader.GetMethodDefinition).Where(x => x.RelativeVirtualAddress != 0))
                {
                    _location = $"{typeName}.{_reader.GetString(method.Name)}";
                    succeeded &= TryVisit(_pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!, pending);
                }
            }

            (access, traversal) = (_access, _traversal);
            return succeeded;
        }

        private bool TryVisit(byte[] il, Queue<(string Path, string Type)> pending)
        {
            for (int i = 0; i < il.Length;)
            {
                OpCode? found = il[i] == 0xFE ? s_opCodes[0x100 + il[i + 1]] : s_opCodes[il[i]];
                if (found is not { } code)
                {
                    return false;
                }

                i += code.Size;
                switch (code.OperandType)
                {
                    case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok:
                        Visit(MetadataTokens.EntityHandle(BitConverter.ToInt32(il, i)), testsType: code == OpCodes.Isinst || code == OpCodes.Castclass, pending);
                        i += 4;
                        break;
                    case OperandType.InlineSwitch:
                        i += 4 + (4 * BitConverter.ToInt32(il, i));
                        break;
                    default:
                        i += GetSize(code.OperandType);
                        break;
                }
            }

            return true;
        }

        private void Visit(EntityHandle handle, bool testsType, Queue<(string Path, string Type)> pending)
        {
            switch (handle.Kind)
            {
                case HandleKind.MethodSpecification:
                    // node.DescendantNodes().OfType<InvocationExpressionSyntax>() など
                    MethodSpecification specification = _reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                    foreach (EntityHandle type in GetTypes(_reader.GetBlobReader(specification.Signature)).Where(IsBodySyntax))
                    {
                        _access ??= $"{GetName((TypeReferenceHandle)type)} in {_location}";
                    }

                    Visit(specification.Method, testsType: false, pending);
                    break;
                case HandleKind.MethodDefinition:
                    AddType(_reader.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType(), pending);
                    break;
                case HandleKind.FieldDefinition:
                    AddType(_reader.GetFieldDefinition((FieldDefinitionHandle)handle).GetDeclaringType(), pending);
                    break;
                case HandleKind.MemberReference:
                    MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)handle);
                    string name = _reader.GetString(member.Name);
                    if (name is "GetOperation" || IsOperation(member.Parent))
                    {
                        _access ??= $"{name} in {_location}";
                    }

                    // 呼び出しを差し替えるための API。必ず本体の中を調べている
                    if (name.StartsWith("GetInterceptab", StringComparison.Ordinal))
                    {
                        (_access, _traversal) = (_access ?? $"{name} in {_location}", _traversal ?? name);
                    }

                    if (s_traversals.Contains(name) && TryGetReference(member.Parent, out string ns, out _) && ns.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal))
                    {
                        _traversal ??= $"{name} in {_location}";
                    }

                    AddType(member.Parent, pending);
                    break;
                default:
                    if (testsType && (IsBodySyntax(handle) || IsOperation(handle)))
                    {
                        _access ??= $"{GetName((TypeReferenceHandle)handle)} in {_location}";
                    }

                    AddType(handle, pending);
                    break;
            }
        }

        private void AddType(EntityHandle handle, Queue<(string Path, string Type)> pending)
        {
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    pending.Enqueue((_path, GetName((TypeDefinitionHandle)handle)));
                    break;
                case HandleKind.TypeSpecification:
                    foreach (EntityHandle type in GetTypes(_reader.GetBlobReader(_reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature)))
                    {
                        AddType(type, pending);
                    }

                    break;
                case HandleKind.TypeReference when GetAssembly((TypeReferenceHandle)handle) is { } assembly:
                    pending.Enqueue((Path.Combine(Path.GetDirectoryName(_path)!, assembly + ".dll"), GetName((TypeReferenceHandle)handle)));
                    break;
            }
        }

        private bool IsBodySyntax(EntityHandle handle)
            => TryGetReference(handle, out string ns, out string name) && ns == "Microsoft.CodeAnalysis.CSharp.Syntax"
                && (name.EndsWith("ExpressionSyntax", StringComparison.Ordinal) || name.EndsWith("StatementSyntax", StringComparison.Ordinal))
                && !s_constantSyntax.Contains(name);

        private bool IsOperation(EntityHandle handle)
            => TryGetReference(handle, out string ns, out string name)
                && (ns == "Microsoft.CodeAnalysis.Operations" || (ns == "Microsoft.CodeAnalysis" && name == "IOperation"))
                && name.EndsWith("Operation", StringComparison.Ordinal);

        private bool TryGetReference(EntityHandle handle, out string ns, out string name)
        {
            (ns, name) = ("", "");
            if (handle.Kind != HandleKind.TypeReference)
            {
                return false;
            }

            TypeReference type = _reader.GetTypeReference((TypeReferenceHandle)handle);
            (ns, name) = (_reader.GetString(type.Namespace), _reader.GetString(type.Name));
            return true;
        }

        /// <returns>ジェネレーターと一緒に配布されている補助ライブラリの名前。.NET や Roslyn 自身なら null。</returns>
        private string? GetAssembly(TypeReferenceHandle handle)
        {
            EntityHandle scope = _reader.GetTypeReference(handle).ResolutionScope;
            while (scope.Kind == HandleKind.TypeReference)
            {
                scope = _reader.GetTypeReference((TypeReferenceHandle)scope).ResolutionScope;
            }

            if (scope.Kind != HandleKind.AssemblyReference)
            {
                return null;
            }

            string name = _reader.GetString(_reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
            return name is "netstandard" or "mscorlib" or "Microsoft.CodeAnalysis" or "Microsoft.CodeAnalysis.CSharp"
                || name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.CodeAnalysis.Workspaces", StringComparison.Ordinal)
                ? null : name;
        }

        private string GetName(TypeDefinitionHandle handle)
        {
            TypeDefinition type = _reader.GetTypeDefinition(handle);
            return type.IsNested ? $"{GetName(type.GetDeclaringType())}+{_reader.GetString(type.Name)}" : GetName(type.Namespace, type.Name);
        }

        private string GetName(TypeReferenceHandle handle)
        {
            TypeReference type = _reader.GetTypeReference(handle);
            return type.ResolutionScope.Kind == HandleKind.TypeReference
                ? $"{GetName((TypeReferenceHandle)type.ResolutionScope)}+{_reader.GetString(type.Name)}"
                : GetName(type.Namespace, type.Name);
        }

        private string GetName(StringHandle ns, StringHandle name)
            => ns.IsNil ? _reader.GetString(name) : $"{_reader.GetString(ns)}.{_reader.GetString(name)}";

        /// <summary>シグネチャの中に現れる型。</summary>
        private static IEnumerable<EntityHandle> GetTypes(BlobReader blob)
        {
            List<EntityHandle> types = [];
            while (blob.RemainingBytes > 0)
            {
                // クラスか値型の印の後には、必ず型の番号が続く
                if ((SignatureTypeCode)blob.ReadByte() is (SignatureTypeCode)SignatureTypeKind.Class or (SignatureTypeCode)SignatureTypeKind.ValueType && blob.RemainingBytes > 0)
                {
                    EntityHandle type = blob.ReadTypeHandle();
                    if (!type.IsNil)
                    {
                        types.Add(type);
                    }
                }
            }

            return types;
        }

        private static int GetSize(OperandType type) => type switch
        {
            OperandType.InlineNone => 0,
            OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
            OperandType.InlineVar => 2,
            OperandType.InlineI8 or OperandType.InlineR => 8,
            _ => 4,
        };
    }
}
