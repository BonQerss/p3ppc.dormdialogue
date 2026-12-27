using System.Buffers.Binary;
using System.Text;

namespace p3ppc.dormdialogue;

// Finds every line a procedure can show on a given day by running its bytecode with the date known
// and every other check (flags, time, choices) treated as unknown, so both branches are followed.
internal class Script
{
    private static readonly DateTime FirstDay = new(2009, 4, 1);

    private readonly string[] _procNames;
    private readonly int[] _procStarts;
    private readonly int[] _jumps;
    private readonly (ushort Op, ushort Arg)[] _code;
    private readonly Dictionary<int, int> _argCounts;
    private readonly HashSet<int> _spoken = new();

    internal Script(byte[] bf, Dictionary<int, int> argCounts)
    {
        _argCounts = argCounts;
        var labels = new Dictionary<int, (string[] Names, int[] Offsets)>();
        (ushort, ushort)[] code = Array.Empty<(ushort, ushort)>();
        int sections = BinaryPrimitives.ReadInt32LittleEndian(bf.AsSpan(0x10));
        for (int i = 0; i < sections; i++)
        {
            var header = bf.AsSpan(0x20 + i * 16);
            int type = BinaryPrimitives.ReadInt32LittleEndian(header);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            int count = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            int offset = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
            if (type == 0 || type == 1)
            {
                var names = new string[count];
                var offsets = new int[count];
                for (int j = 0; j < count; j++)
                {
                    var entry = bf.AsSpan(offset + j * size, size);
                    int end = entry[..24].IndexOf((byte)0);
                    names[j] = Encoding.ASCII.GetString(entry[..(end < 0 ? 24 : end)]);
                    offsets[j] = BinaryPrimitives.ReadInt32LittleEndian(entry[24..]);
                }
                labels[type] = (names, offsets);
            }
            else if (type == 2)
            {
                code = new (ushort, ushort)[count];
                for (int j = 0; j < count; j++)
                {
                    code[j] = (BinaryPrimitives.ReadUInt16LittleEndian(bf.AsSpan(offset + j * 4)), BinaryPrimitives.ReadUInt16LittleEndian(bf.AsSpan(offset + j * 4 + 2)));
                }
            }
            else if (type == 3)
            {
                ReadSpeakers(bf.AsSpan(offset, size * count));
            }
        }

        _procNames = labels.TryGetValue(0, out var procs) ? procs.Names : Array.Empty<string>();
        _procStarts = labels.TryGetValue(0, out procs) ? procs.Offsets : Array.Empty<int>();
        _jumps = labels.TryGetValue(1, out var jumps) ? jumps.Offsets : Array.Empty<int>();
        _code = code;
    }

    internal string ProcName(int proc) => proc >= 0 && proc < _procNames.Length ? _procNames[proc] : "";

    // A message with a speaker name is someone talking, not narration
    internal bool IsSpoken(int line) => _spoken.Contains(line);

    // Message script: dialog list at 0x20 (kind, offset from 0x20); a message's speaker id is at +0x1A, 0xFFFF for none
    private void ReadSpeakers(ReadOnlySpan<byte> bmd)
    {
        if (bmd.Length < 0x20 || BinaryPrimitives.ReadUInt32LittleEndian(bmd[8..]) != 0x3147534D)
        {
            return;
        }

        int dialogs = BinaryPrimitives.ReadInt32LittleEndian(bmd[0x18..]);
        for (int i = 0; i < dialogs && 0x28 + i * 8 <= bmd.Length; i++)
        {
            int kind = BinaryPrimitives.ReadInt32LittleEndian(bmd[(0x20 + i * 8)..]);
            int start = 0x20 + BinaryPrimitives.ReadInt32LittleEndian(bmd[(0x24 + i * 8)..]);
            if (kind == 0 && start >= 0 && start + 0x1C <= bmd.Length && BinaryPrimitives.ReadUInt16LittleEndian(bmd[(start + 0x1A)..]) != 0xFFFF)
            {
                _spoken.Add(i);
            }
        }
    }

    // Message ids are kept as is, selection ids as -1 - id
    internal HashSet<int> Lines(int proc, int day)
    {
        var lines = new HashSet<int>();
        if (proc >= 0 && proc < _procStarts.Length)
        {
            var date = FirstDay.AddDays(day);
            Run(_procStarts[proc], day, date.Month, date.Day, lines);
        }
        return lines;
    }

    private void Run(int start, int day, int month, int dayOfMonth, HashSet<int> lines)
    {
        var seen = new HashSet<string>();
        var todo = new Stack<(int, int?[])>();
        todo.Push((start, Array.Empty<int?>()));

        while (todo.Count > 0)
        {
            var (pc, initial) = todo.Pop();
            var stack = new List<int?>(initial);
            int? reg = null;

            while (pc >= 0 && pc < _code.Length && seen.Add($"{pc}|{string.Join(",", stack)}"))
            {
                var (op, arg) = _code[pc++];
                switch (op)
                {
                    case 0: // PUSHI
                        stack.Add(pc < _code.Length ? _code[pc].Op | (_code[pc].Arg << 16) : null);
                        pc++;
                        break;
                    case 1: // PUSHF
                        stack.Add(null);
                        pc++;
                        break;
                    case 2 or 3 or 30 or 31 or 34:
                        stack.Add(null);
                        break;
                    case 29: // PUSHIS
                        stack.Add((short)arg);
                        break;
                    case 4: // PUSHREG
                        stack.Add(reg);
                        break;
                    case 5 or 6 or 32 or 33:
                        Pop(stack);
                        break;
                    case 8: // COMM
                        var args = new int?[_argCounts.GetValueOrDefault(arg)];
                        for (int i = 0; i < args.Length; i++)
                        {
                            args[i] = Pop(stack);
                        }
                        reg = Call(arg, args, day, month, dayOfMonth, lines);
                        break;
                    case 9 or 10 or 12: // END, JUMP, RUN
                        pc = -1;
                        break;
                    case 13: // GOTO
                        pc = arg < _jumps.Length ? _jumps[arg] : -1;
                        break;
                    case 18: // MINUS
                        var negated = Pop(stack);
                        stack.Add(-negated);
                        break;
                    case 19: // NOT
                        var value = Pop(stack);
                        stack.Add(value == null ? null : value == 0 ? 1 : 0);
                        break;
                    case >= 14 and <= 17 or >= 20 and <= 27:
                        var left = Pop(stack);
                        var right = Pop(stack);
                        stack.Add(Binary(op, left, right));
                        break;
                    case 28: // IF
                        var condition = Pop(stack);
                        int target = arg < _jumps.Length ? _jumps[arg] : -1;
                        if (condition == null)
                        {
                            todo.Push((target, stack.ToArray()));
                        }
                        else if (condition == 0)
                        {
                            pc = target;
                        }
                        break;
                }
            }
        }
    }

    private static int? Call(int function, int?[] args, int day, int month, int dayOfMonth, HashSet<int> lines)
    {
        switch (function)
        {
            case 0x0000 when args[0] != null: // MSG
                lines.Add(args[0]!.Value);
                return null;
            case 0x0003 when args[0] != null: // SEL
                lines.Add(-1 - args[0]!.Value);
                return null;
            case 0x0030:
                return month;
            case 0x0031:
                return dayOfMonth;
            case 0x0034 when args[0] != null && args[1] != null: // GET_DAY
                return args[0] == month && args[1] == dayOfMonth ? 1 : 0;
            case 0x0035 when args.All(a => a != null): // CHK_DAYS_STARTEND
                int? from = DayOf(args[0]!.Value, args[1]!.Value);
                int? to = DayOf(args[2]!.Value, args[3]!.Value);
                return from == null || to == null ? null : from <= day && day <= to ? 1 : 0;
            default:
                return null;
        }
    }

    private static int? Binary(int op, int? left, int? right)
    {
        if (op == 20)
        {
            if (left is not (null or 0) || right is not (null or 0)) return 1;
            return left == 0 && right == 0 ? 0 : null;
        }
        if (op == 21)
        {
            if (left == 0 || right == 0) return 0;
            return left != null && right != null ? 1 : null;
        }
        if (left == null || right == null) return null;
        int l = left.Value, r = right.Value;
        return op switch
        {
            14 => l + r,
            15 => l - r,
            16 => l * r,
            17 => r == 0 ? null : l / r,
            22 => l == r ? 1 : 0,
            23 => l != r ? 1 : 0,
            24 => l < r ? 1 : 0,
            25 => l > r ? 1 : 0,
            26 => l <= r ? 1 : 0,
            _ => l >= r ? 1 : 0,
        };
    }

    private static int? Pop(List<int?> stack)
    {
        if (stack.Count == 0) return null;
        var value = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return value;
    }

    private static int? DayOf(int month, int day)
    {
        try
        {
            return (int)(new DateTime(month >= 4 ? 2009 : 2010, month, day) - FirstDay).TotalDays;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
