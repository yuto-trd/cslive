namespace Cslive.Interpretation.Incremental;

/// <summary>
/// 前回から変わった宣言の名前。どのメソッドを変換し直す必要があるかは、変わった名前を使っているかどうかで判断する。
/// </summary>
internal sealed class NameChanges
{
    private readonly HashSet<uint> _members = [];
    private readonly HashSet<uint> _types = [];

    /// <summary>名前からは影響範囲が分からず、すべてを変換し直す必要がある。</summary>
    public bool IsUnbounded { get; private set; }

    /// <param name="previous">ファイルのパスから、前回の宣言への対応。変わっていないファイルは、今回と同じオブジェクトにしておく。</param>
    /// <param name="current">今回の宣言への対応。</param>
    public void Compare(IReadOnlyDictionary<string, DeclarationSet> previous, IReadOnlyDictionary<string, DeclarationSet> current)
    {
        Dictionary<string, HashSet<uint>> oldTypes = GetTypes(previous.Values);
        Dictionary<string, HashSet<uint>> newTypes = GetTypes(current.Values);
        foreach (string file in previous.Keys.Union(current.Keys))
        {
            DeclarationSet before = previous.GetValueOrDefault(file, DeclarationSet.Empty);
            DeclarationSet after = current.GetValueOrDefault(file, DeclarationSet.Empty);
            if (ReferenceEquals(before, after))
            {
                continue;
            }

            bool changesMeaning = before.Overrides != after.Overrides;
            Dictionary<(string, DeclarationKind), Declaration> removed = before.Declarations.ToDictionary(x => (x.Key, x.Kind));
            foreach (Declaration declaration in after.Declarations)
            {
                if (!removed.Remove((declaration.Key, declaration.Kind), out Declaration? old) || old.Hash != declaration.Hash || changesMeaning)
                {
                    Add(declaration);
                    if (old is not null)
                    {
                        Add(old);
                    }
                }
            }

            foreach (Declaration declaration in removed.Values)
            {
                Add(declaration);
            }
        }

        void Add(Declaration declaration)
        {
            HashSet<uint>? oldHeaders = oldTypes.GetValueOrDefault(declaration.Owner);
            HashSet<uint>? newHeaders = newTypes.GetValueOrDefault(declaration.Owner);
            switch (declaration.Kind)
            {
                case DeclarationKind.Global:
                    IsUnbounded = true;
                    break;
                case DeclarationKind.Type:
                    _types.UnionWith(declaration.Names);
                    break;

                // 部分型の宣言が増減しただけなら、型の性質は変わらない
                case DeclarationKind.TypePart when oldHeaders is null || newHeaders is null || !oldHeaders.SetEquals(newHeaders):
                    _types.UnionWith(declaration.Names);
                    break;

                // 型ごと増減した場合は、型の名前だけで足りる
                case DeclarationKind.Member when oldHeaders is not null && newHeaders is not null:
                case DeclarationKind.Unowned:
                    _members.UnionWith(declaration.Names);
                    break;
            }
        }
    }

    /// <summary>
    /// 変わった型や定数を使っている宣言も、意味が変わったものとして扱う。新しく見つからなくなるまで繰り返す。
    /// 変わった型の値を使うコードには、その型の名前か、その型を宣言に含むメンバーの名前が必ず書かれている。
    /// </summary>
    public void Propagate(IEnumerable<DeclarationSet> current)
    {
        List<Declaration> pending = [.. current.SelectMany(x => x.Declarations)];
        while (!IsUnbounded && pending.RemoveAll(TryAdd) > 0)
        {
        }

        bool TryAdd(Declaration declaration)
        {
            if (!Array.Exists(declaration.Types, _types.Contains) && !Array.Exists(declaration.Values, x => _types.Contains(x) || _members.Contains(x)))
            {
                return false;
            }

            IsUnbounded |= declaration.Kind is DeclarationKind.Global;
            (declaration.Kind is DeclarationKind.Type or DeclarationKind.TypePart ? _types : _members).UnionWith(declaration.Names);
            return true;
        }
    }

    public bool Affects(uint[] names) => Array.Exists(names, x => _members.Contains(x) || _types.Contains(x));

    /// <summary>宣言されている型と、名前しか書かれていない宣言の内容。</summary>
    private static Dictionary<string, HashSet<uint>> GetTypes(IEnumerable<DeclarationSet> sets)
    {
        Dictionary<string, HashSet<uint>> types = new(StringComparer.Ordinal);
        foreach (Declaration declaration in sets.SelectMany(x => x.Declarations))
        {
            if (declaration.Kind is not (DeclarationKind.Type or DeclarationKind.TypePart))
            {
                continue;
            }

            if (!types.TryGetValue(declaration.Owner, out HashSet<uint>? headers))
            {
                types.Add(declaration.Owner, headers = []);
            }

            if (declaration.Kind == DeclarationKind.TypePart)
            {
                headers.Add(declaration.Hash);
            }
        }

        return types;
    }
}
