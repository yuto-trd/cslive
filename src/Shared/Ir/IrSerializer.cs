namespace Cslive.Ir;

/// <summary>IR のどこまでを書くか。</summary>
internal enum IrDetail
{
    Full,

    /// <summary>行番号を除く。</summary>
    WithoutLines,

    /// <summary>行番号と、中で宣言された関数の内容を除く。その関数自身が行うことだけが残る。</summary>
    OwnCode,
}

/// <summary>IR を小さなバイト列にする。文字列は番号に置き換えて書く。</summary>
internal static class IrSerializer
{
    private enum Tag : byte
    {
        Null, Node, NodeArray, Int32, Int32Array, String, StringArray, True, False, Method, Function,
        Char, SByte, Byte, Int16, UInt16, UInt32, Int64, UInt64, Single, Double, Decimal,
        BinaryOp, UnaryOp, CallKind, RefKind, RegionKind,
    }

    /// <param name="detail">読み戻すなら Full。それ以外は、2 つの IR を比べるために使う。</param>
    public static byte[] Write(IrNode node, IrStrings strings, IrDetail detail = IrDetail.Full)
    {
        var stream = new MemoryStream();
        using var writer = new Writer(stream, strings, node, detail);
        writer.WriteValue(node);
        writer.Flush();
        return stream.ToArray();
    }

    public static IrNode Read(ReadOnlyMemory<byte> bytes, IrFile file)
    {
        ArraySegment<byte> segment = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(bytes, out ArraySegment<byte> array) ? array : bytes.ToArray();
        using var reader = new Reader(new MemoryStream(segment.Array!, segment.Offset, segment.Count), file);
        return (IrNode)reader.ReadValue()!;
    }

    private sealed class Writer(Stream stream, IrStrings strings, IrNode root, IrDetail detail) : BinaryWriter(stream)
    {
        public void WriteValue(object? value)
        {
            switch (value)
            {
                case null:
                    Write((byte)Tag.Null);
                    break;
                case IrNode node:
                    Write((byte)Tag.Node);
                    WriteNode(node);
                    break;
                case IrNode[] nodes:
                    Write((byte)Tag.NodeArray);
                    Write7BitEncodedInt(nodes.Length);
                    foreach (IrNode node in nodes)
                    {
                        WriteNode(node);
                    }

                    break;
                case string text:
                    Write((byte)Tag.String);
                    WriteString(text);
                    break;
                case string[] texts:
                    Write((byte)Tag.StringArray);
                    WriteStrings(texts);
                    break;
                case bool flag:
                    Write((byte)(flag ? Tag.True : Tag.False));
                    break;
                case int number:
                    Write((byte)Tag.Int32);
                    WriteInt(number);
                    break;
                case int[] numbers:
                    Write((byte)Tag.Int32Array);
                    WriteInts(numbers);
                    break;
                case MethodRef method:
                    Write((byte)Tag.Method);
                    WriteString(method.DeclaringType);
                    WriteString(method.Name);
                    WriteStrings(method.ParameterTypes);
                    WriteStrings(method.TypeArguments);
                    WriteString(method.ReturnType);
                    WriteInt(method.Id);
                    break;
                case FunctionInfo function:
                    Write((byte)Tag.Function);
                    WriteString(function.Name);
                    Write((byte)function.Flags);
                    Write7BitEncodedInt(function.ParameterCount);
                    WriteStrings(function.ParameterNames);
                    WriteString(function.ReturnType);
                    WriteStrings(function.SlotTypes);
                    WriteInts(function.BoxedSlots);
                    WriteInts(function.CapturedFrom);
                    WriteInts(function.CapturedTo);
                    WriteStrings(function.CapturedNames);
                    WriteString(function.File);
                    break;
                case BinaryOp op:
                    Write((byte)Tag.BinaryOp);
                    Write((byte)op);
                    break;
                case UnaryOp op:
                    Write((byte)Tag.UnaryOp);
                    Write((byte)op);
                    break;
                case CallKind kind:
                    Write((byte)Tag.CallKind);
                    Write((byte)kind);
                    break;
                case RefKind kind:
                    Write((byte)Tag.RefKind);
                    Write((byte)kind);
                    break;
                case RegionKind kind:
                    Write((byte)Tag.RegionKind);
                    Write((byte)kind);
                    break;
                case char x: Write((byte)Tag.Char); Write((ushort)x); break;
                case sbyte x: Write((byte)Tag.SByte); Write(x); break;
                case byte x: Write((byte)Tag.Byte); Write(x); break;
                case short x: Write((byte)Tag.Int16); Write(x); break;
                case ushort x: Write((byte)Tag.UInt16); Write(x); break;
                case uint x: Write((byte)Tag.UInt32); Write(x); break;
                case long x: Write((byte)Tag.Int64); Write(x); break;
                case ulong x: Write((byte)Tag.UInt64); Write(x); break;
                case float x: Write((byte)Tag.Single); Write(x); break;
                case double x: Write((byte)Tag.Double); Write(x); break;
                case decimal x: Write((byte)Tag.Decimal); Write(x); break;
                default:
                    throw new NotSupportedException($"Value cannot be written to IR: {value.GetType()}");
            }
        }

        private void WriteNode(IrNode node)
        {
            Write((byte)node.Op);
            if (detail == IrDetail.OwnCode && node.Op == Op.Function && node != root)
            {
                return;
            }

            Write7BitEncodedInt(detail == IrDetail.Full ? node.Line : 0);
            Write((byte)node.Operands.Length);
            foreach (object? operand in node.Operands)
            {
                WriteValue(operand);
            }
        }

        private void WriteString(string text) => Write7BitEncodedInt(strings.GetIndex(text));

        // -1 などの小さな負の数も 1 バイトで済むように、符号を最下位のビットに移す
        private void WriteInt(int value) => Write7BitEncodedInt((value << 1) ^ (value >> 31));

        private void WriteStrings(string[] texts)
        {
            Write7BitEncodedInt(texts.Length);
            foreach (string text in texts)
            {
                WriteString(text);
            }
        }

        private void WriteInts(int[] values)
        {
            Write7BitEncodedInt(values.Length);
            foreach (int value in values)
            {
                Write7BitEncodedInt(value);
            }
        }
    }

    private sealed class Reader(Stream stream, IrFile file) : BinaryReader(stream)
    {
        public object? ReadValue()
        {
            var tag = (Tag)ReadByte();
            switch (tag)
            {
                case Tag.Null: return null;
                case Tag.Node: return ReadNode();
                case Tag.NodeArray:
                    var nodes = new IrNode[Read7BitEncodedInt()];
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        nodes[i] = ReadNode();
                    }

                    return nodes;
                case Tag.String: return ReadText();
                case Tag.StringArray: return ReadTexts();
                case Tag.True: return true;
                case Tag.False: return false;
                case Tag.Int32: return ReadInt();
                case Tag.Int32Array: return ReadInts();
                case Tag.Method:
                    return new MethodRef
                    {
                        DeclaringType = ReadText(),
                        Name = ReadText(),
                        ParameterTypes = ReadTexts(),
                        TypeArguments = ReadTexts(),
                        ReturnType = ReadText(),
                        Id = ReadInt(),
                    };
                case Tag.Function:
                    return new FunctionInfo
                    {
                        Name = ReadText(),
                        Flags = (FunctionFlags)ReadByte(),
                        ParameterCount = Read7BitEncodedInt(),
                        ParameterNames = ReadTexts(),
                        ReturnType = ReadText(),
                        SlotTypes = ReadTexts(),
                        BoxedSlots = ReadInts(),
                        CapturedFrom = ReadInts(),
                        CapturedTo = ReadInts(),
                        CapturedNames = ReadTexts(),
                        File = ReadText(),
                    };
                case Tag.BinaryOp: return (BinaryOp)ReadByte();
                case Tag.UnaryOp: return (UnaryOp)ReadByte();
                case Tag.CallKind: return (CallKind)ReadByte();
                case Tag.RefKind: return (RefKind)ReadByte();
                case Tag.RegionKind: return (RegionKind)ReadByte();
                case Tag.Char: return (char)ReadUInt16();
                case Tag.SByte: return ReadSByte();
                case Tag.Byte: return ReadByte();
                case Tag.Int16: return ReadInt16();
                case Tag.UInt16: return ReadUInt16();
                case Tag.UInt32: return ReadUInt32();
                case Tag.Int64: return ReadInt64();
                case Tag.UInt64: return ReadUInt64();
                case Tag.Single: return ReadSingle();
                case Tag.Double: return ReadDouble();
                case Tag.Decimal: return ReadDecimal();
                default: throw new InvalidDataException($"Could not read IR: {tag}");
            }
        }

        private IrNode ReadNode()
        {
            var op = (Op)ReadByte();
            int line = Read7BitEncodedInt();
            var operands = new object?[ReadByte()];
            for (int i = 0; i < operands.Length; i++)
            {
                operands[i] = ReadValue();
            }

            return new IrNode(op, operands) { Line = line };
        }

        private string ReadText() => file.GetString(Read7BitEncodedInt());

        private int ReadInt()
        {
            int value = Read7BitEncodedInt();
            return (int)((uint)value >> 1) ^ -(value & 1);
        }

        private string[] ReadTexts()
        {
            var texts = new string[Read7BitEncodedInt()];
            for (int i = 0; i < texts.Length; i++)
            {
                texts[i] = ReadText();
            }

            return texts;
        }

        private int[] ReadInts()
        {
            var values = new int[Read7BitEncodedInt()];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = Read7BitEncodedInt();
            }

            return values;
        }
    }
}
