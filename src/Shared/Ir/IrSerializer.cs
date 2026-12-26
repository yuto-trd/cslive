namespace Cslive.Ir;

/// <summary>IR を小さなバイト列にする。同じ文字列 (型名など) が何度も現れるので、番号に置き換えて書く。</summary>
internal static class IrSerializer
{
    private enum Tag : byte
    {
        Null, Node, NodeArray, Int32, Int32Array, String, StringArray, True, False, Method, Function,
        Char, SByte, Byte, Int16, UInt16, UInt32, Int64, UInt64, Single, Double, Decimal,
        BinaryOp, UnaryOp, CallKind, RefKind, RegionKind,
    }

    public static byte[] Write(IrNode node)
    {
        var stream = new MemoryStream();
        using var writer = new Writer(stream);
        writer.WriteValue(node);
        writer.Flush();
        return stream.ToArray();
    }

    public static IrNode Read(ReadOnlyMemory<byte> bytes)
    {
        ArraySegment<byte> segment = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(bytes, out ArraySegment<byte> array) ? array : bytes.ToArray();
        using var reader = new Reader(new MemoryStream(segment.Array!, segment.Offset, segment.Count));
        return (IrNode)reader.ReadValue()!;
    }

    private sealed class Writer(Stream stream) : BinaryWriter(stream)
    {
        private readonly Dictionary<string, int> _strings = new(StringComparer.Ordinal);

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
                    Write(number);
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
                    Write(method.Id);
                    break;
                case FunctionInfo function:
                    Write((byte)Tag.Function);
                    WriteString(function.Name);
                    Write((byte)function.Flags);
                    Write7BitEncodedInt(function.ParameterCount);
                    WriteString(function.ReturnType);
                    WriteStrings(function.SlotTypes);
                    WriteInts(function.BoxedSlots);
                    WriteInts(function.CapturedFrom);
                    WriteInts(function.CapturedTo);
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
            Write7BitEncodedInt(node.Line);
            Write((byte)node.Operands.Length);
            foreach (object? operand in node.Operands)
            {
                WriteValue(operand);
            }
        }

        private void WriteString(string text)
        {
            if (_strings.TryGetValue(text, out int index))
            {
                Write7BitEncodedInt(index);
                return;
            }

            _strings.Add(text, _strings.Count + 1);
            Write7BitEncodedInt(0);

            // 不正なサロゲートを含む文字列リテラルも壊さないよう、UTF-8 ではなく文字の並びのまま書く
            Write7BitEncodedInt(text.Length);
            foreach (char c in text)
            {
                Write7BitEncodedInt(c);
            }
        }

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

    private sealed class Reader(Stream stream) : BinaryReader(stream)
    {
        private readonly List<string> _strings = [];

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
                case Tag.Int32: return ReadInt32();
                case Tag.Int32Array: return ReadInts();
                case Tag.Method:
                    return new MethodRef
                    {
                        DeclaringType = ReadText(),
                        Name = ReadText(),
                        ParameterTypes = ReadTexts(),
                        TypeArguments = ReadTexts(),
                        ReturnType = ReadText(),
                        Id = ReadInt32(),
                    };
                case Tag.Function:
                    return new FunctionInfo
                    {
                        Name = ReadText(),
                        Flags = (FunctionFlags)ReadByte(),
                        ParameterCount = Read7BitEncodedInt(),
                        ReturnType = ReadText(),
                        SlotTypes = ReadTexts(),
                        BoxedSlots = ReadInts(),
                        CapturedFrom = ReadInts(),
                        CapturedTo = ReadInts(),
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

        private string ReadText()
        {
            int index = Read7BitEncodedInt();
            if (index > 0)
            {
                return _strings[index - 1];
            }

            string text = string.Create(Read7BitEncodedInt(), this, static (span, reader) =>
            {
                for (int i = 0; i < span.Length; i++)
                {
                    span[i] = (char)reader.Read7BitEncodedInt();
                }
            });
            _strings.Add(text);
            return text;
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
