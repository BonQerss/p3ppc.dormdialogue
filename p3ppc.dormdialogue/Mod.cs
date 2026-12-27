using System.Runtime.InteropServices;
using System.Text.Json;
using p3ppc.dormdialogue.Configuration;
using p3ppc.dormdialogue.Template;
using Reloaded.Hooks.Definitions;
using Reloaded.Mod.Interfaces;

namespace p3ppc.dormdialogue
{
    public unsafe class Mod : ModBase
    {
        // The social link "!" bubble
        private const int LinkIcon = 1;
        private const int DormMajor = 7;
        private const int Member = 0;
        private const int Door = 1;

        private readonly IReloadedHooks _hooks;
        private Config _configuration;

        private IHook<Field2dUpdateDelegate>? _updateHook;
        private QueueIconDelegate? _queueIcon;
        private GetSelectedDelegate? _getSelected;
        private GetTotalDayDelegate? _getTotalDay;
        private nint _layerOn;
        private nint _layerOff;

        private readonly Dictionary<int, int> _argCounts = new();
        private readonly HashSet<(int Room, int Kind, int Proc, int Day)> _talked = new();
        private readonly Dictionary<(int, int), bool> _newToday = new();
        private Script? _script;
        private Script? _doorScript;
        private (nint, int, int) _scriptKey;
        private (nint, int, int) _doorKey;
        private int _day = -1;

        public Mod(ModContext context)
        {
            _hooks = context.Hooks!;
            _configuration = context.Configuration;
            var modLoader = context.ModLoader;

            if (!Utils.Initialise(context.Logger, _configuration, modLoader) || !LoadArgCounts())
            {
                return;
            }

            Utils.SigScan("48 89 5C 24 18 48 89 6C 24 20 57 48 83 EC 40 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 44 24 30 48 8B F9 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B 87 E0 00 00 00", "Field2dUpdate", address =>
            {
                _updateHook = _hooks.CreateHook<Field2dUpdateDelegate>(Field2dUpdate, address).Activate();
            });

            Utils.SigScan("48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 48 89 7C 24 20 41 56 48 83 EC 20 44 8B F1 49 8B F9", "QueueIcon", address =>
            {
                _queueIcon = _hooks.CreateWrapper<QueueIconDelegate>(address, out _);
            });

            Utils.SigScan("F6 00 02 48 8B CF 4C 89 7C 24 30 48 8D 05 ?? ?? ?? ?? 4C 8D 3D", "IconLayers", address =>
            {
                _layerOff = Utils.GetGlobalAddress(address + 14);
                _layerOn = Utils.GetGlobalAddress(address + 21);
            });

            Utils.SigScan("40 53 48 83 EC 20 48 8B D9 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 48 8B CB E8 ?? ?? ?? ?? 8B 50 08 83 FA FF 74 ??", "GetSelectedInteractable", address =>
            {
                _getSelected = _hooks.CreateWrapper<GetSelectedDelegate>(address, out _);
            });

            Utils.SigScan("E8 ?? ?? ?? ?? 0F BF C8 89 0D ?? ?? ?? ?? 89 74 24 ??", "GetTotalDay", address =>
            {
                _getTotalDay = _hooks.CreateWrapper<GetTotalDayDelegate>(Utils.GetGlobalAddress(address + 1), out _);
            });
        }

        private nint Field2dUpdate(nint field)
        {
            nint taskBefore = *(nint*)(field + 0xE8);
            nint result = _updateHook!.OriginalFunction(field);

            nint list = *(nint*)(field + 0xE0);
            int room = *(byte*)(field + 4) << 8 | *(byte*)(field + 5);
            if (list == 0 || room >> 8 != DormMajor || _queueIcon == null || _getSelected == null || _getTotalDay == null || _layerOn == 0 || !LoadScript(field, room))
            {
                return result;
            }

            LoadDoorScript(field, room);
            int day = (short)_getTotalDay();
            if (*(nint*)(field + 0xE8) != 0)
            {
                if (taskBefore == 0 && IsTalker(_getSelected(list), out int talkedKind, out int talkedProc))
                {
                    _talked.Add((room, talkedKind, talkedProc, day));
                    _newToday.Clear();
                }
                return result;
            }

            nint layer = (*(uint*)*(nint*)(list + 0x30) & 2) != 0 ? _layerOn : _layerOff;
            for (nint entry = *(nint*)(list + 0x10); entry != 0; entry = *(nint*)(entry + 0x18))
            {
                nint npc = *(nint*)(entry + 0x28);
                if (IsTalker(npc, out int kind, out int proc) && !_talked.Contains((room, kind, proc, day)) && HasNewLines(kind, proc, day))
                {
                    nint position = *(nint*)(npc + 8);
                    _queueIcon(*(short*)(position + 4), *(short*)(position + 6), LinkIcon, layer);
                }
            }
            return result;
        }

        // The room's NPC script, reread on every room change since mods may replace it
        private bool LoadScript(nint field, int room)
        {
            nint ptr = *(nint*)(field + 0x80);
            int size = *(int*)(field + 0x88);
            if (ptr == 0 || size < 0x30 || *(uint*)(ptr + 8) != 0x30574C46)
            {
                return false;
            }

            if (_scriptKey != (ptr, size, room))
            {
                _script = Read(ptr, size);
                _scriptKey = (ptr, size, room);
                _newToday.Clear();
            }
            return true;
        }

        // The room doors are on the 2F and 3F hallways; their knocks are in the room's hit script
        private void LoadDoorScript(nint field, int room)
        {
            nint ptr = *(nint*)(field + 0xB0);
            int size = *(int*)(field + 0xB8);
            if ((room & 0xFF) is not (3 or 4) || ptr == 0 || size < 0x30 || *(uint*)(ptr + 8) != 0x30574C46)
            {
                _doorScript = null;
                return;
            }

            if (_doorKey != (ptr, size, room) || _doorScript == null)
            {
                _doorScript = Read(ptr, size);
                _doorKey = (ptr, size, room);
                _newToday.Clear();
            }
        }

        private Script Read(nint ptr, int size)
        {
            var bytes = new byte[size];
            Marshal.Copy(ptr, bytes, 0, size);
            return new Script(bytes, _argCounts);
        }

        // Dorm members talk through SCR_<name> procedures and their doors through HIT_SCRIPT_<n>;
        // social link spawns, the Dark Hour shadows and the shared script are left alone
        private bool IsTalker(nint npc, out int kind, out int proc)
        {
            kind = proc = -1;
            nint parameters = npc == 0 ? 0 : *(nint*)(npc + 0x10);
            if (parameters == 0 || (*(byte*)(parameters + 2) & 2) != 0)
            {
                return false;
            }

            kind = *(int*)npc;
            proc = *(int*)(parameters + 8);
            if (kind == Member && *(short*)(npc + 0x20) == 0)
            {
                string name = _script!.ProcName(proc);
                return name.StartsWith("SCR_") && !name.Contains("KAGE");
            }

            return kind == Door && _doorScript != null && _doorScript.ProcName(proc).StartsWith("HIT_SCRIPT_");
        }

        // A member is new when today's procedure can say something it couldn't yesterday;
        // a door when knocking today gets someone to answer, since most days nobody is in
        private bool HasNewLines(int kind, int proc, int day)
        {
            if (day != _day)
            {
                _day = day;
                _newToday.Clear();
            }

            if (!_newToday.TryGetValue((kind, proc), out bool result))
            {
                var script = kind == Door ? _doorScript! : _script!;
                var today = script.Lines(proc, day);
                if (kind == Door)
                {
                    result = today.Any(script.IsSpoken);
                }
                else
                {
                    var yesterday = script.Lines(proc, Math.Max(day - 1, 0));
                    result = today.Any(line => !yesterday.Contains(line));
                }
                _newToday[(kind, proc)] = result;
                Utils.LogDebug($"{script.ProcName(proc)} on day {day}: {(result ? "new lines" : "nothing new")}.");
            }
            return result;
        }

        // Functions.json holds each flowscript function's argument count, needed to follow the script's stack
        private bool LoadArgCounts()
        {
            try
            {
                using var stream = typeof(Mod).Assembly.GetManifestResourceStream("Functions.json")!;
                foreach (var (index, count) in JsonSerializer.Deserialize<Dictionary<string, int>>(stream)!)
                {
                    _argCounts[Convert.ToInt32(index, 16)] = count;
                }
                return true;
            }
            catch (Exception e)
            {
                Utils.LogError($"Couldn't read the function list: {e.Message}");
                return false;
            }
        }

        public override void ConfigurationUpdated(Config configuration)
        {
            _configuration = configuration;
            Utils.UpdateConfig(configuration);
        }

        private delegate nint Field2dUpdateDelegate(nint field);

        private delegate void QueueIconDelegate(int x, int y, int type, nint layer);

        private delegate nint GetSelectedDelegate(nint list);

        private delegate int GetTotalDayDelegate();

#pragma warning disable CS8618
        public Mod() { }
#pragma warning restore CS8618
    }
}
