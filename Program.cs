// MGS Delta trainer: Numpad 1 invincible, Numpad 2 infinite ammo, Numpad 3 invisible to enemy eyes.
//
// Works on the original MGS3 logic that the remake runs underneath:
//   invincible  - bit 0 of the game's debug flag word (the damage code returns early while bits 0-1
//                 are set), plus life kept at its maximum.
//   ammo        - the legacy weapon table (0x58 bytes a weapon): +0x28 ammo in total, +0x2C loaded.
//                 Values are held at their highest seen while on, so nothing is handed out that the
//                 player did not have.
//   invisible   - the debug "enemy eye" switch: while nonzero the guards' sight checks are skipped.
// Every address is found by a byte signature in the running game, so a game patch that keeps these
// functions keeps the trainer working; a patch that breaks one is reported by name.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MGSDeltaTrainer
{
    static class Program
    {
        static readonly object Gate = new object();
        static Game game;
        static bool invincible, ammo, invisible;
        static Log log;

        static void Main(string[] args)
        {
            Console.Title = "MGS Delta Trainer";
            log = new Log(Path.Combine(AppContext.BaseDirectory, "trainer.log"));
            Speech.Init(log);
            Console.CancelKeyPress += (s, e) => { Shutdown(); };
            AppDomain.CurrentDomain.ProcessExit += (s, e) => Shutdown();

            // --with-game: start MGS Delta through Steam, and close the trainer when the game closes.
            bool withGame = args.Any(a => a.Equals("--with-game", StringComparison.OrdinalIgnoreCase));
            DateTime startedAt = DateTime.Now;
            bool everAttached = false;
            if (withGame && Process.GetProcessesByName("MGSDelta-Win64-Shipping").Length == 0)
            {
                try { Process.Start(new ProcessStartInfo("steam://rungameid/2417610") { UseShellExecute = true }); }
                catch (Exception ex) { log.Write("cannot start the game: " + ex.Message); }
            }

            Say("MGS Delta trainer started. Numpad 1 invincible, Numpad 2 infinite ammo, Numpad 3 invisible.");
            bool saidWaiting = false;
            var keys = new Hotkeys();
            while (true)
            {
                try
                {
                    if (game == null || game.HasExited)
                    {
                        if (game != null)
                        {
                            game = null;
                            if (withGame) { log.Write("game closed, trainer closing"); return; }
                            Say("Game closed. Waiting for it.");
                        }
                        game = Game.TryAttach(log, out string why);
                        if (game == null)
                        {
                            if (withGame && !everAttached && DateTime.Now - startedAt > TimeSpan.FromMinutes(5))
                            {
                                Say("The game did not start. Trainer closing.");
                                return;
                            }
                            if (!saidWaiting && why != null) { Say(why); saidWaiting = true; }
                            Thread.Sleep(1000);
                            continue;
                        }
                        saidWaiting = false;
                        everAttached = true;
                        Speech.UseGameQueue(game.SpeechQueueAvailable);
                        Say("Trainer attached to the game.");
                    }

                    if (game.IsForeground())
                    {
                        if (keys.Pressed(Hotkeys.VK_NUMPAD1)) Toggle(ref invincible, "Invincible");
                        if (keys.Pressed(Hotkeys.VK_NUMPAD2)) ToggleAmmo();
                        if (keys.Pressed(Hotkeys.VK_NUMPAD3)) Toggle(ref invisible, "Invisible");
                    }
                    else keys.Reset();

                    lock (Gate) game.Apply(invincible, ammo, invisible);
                }
                catch (Exception ex)
                {
                    log.Write("loop error: " + ex);
                    Thread.Sleep(500);
                }
                Thread.Sleep(30);
            }
        }

        static void Toggle(ref bool flag, string name)
        {
            lock (Gate) flag = !flag;
            Say(name + (flag ? " on" : " off"), true);
        }

        static void ToggleAmmo()
        {
            lock (Gate)
            {
                ammo = !ammo;
                if (ammo) game.StartAmmoFreeze();
            }
            Say("Infinite ammo" + (ammo ? " on" : " off"), true);
        }

        static int shutDown;
        static void Shutdown()
        {
            if (Interlocked.Exchange(ref shutDown, 1) != 0) return;
            try { lock (Gate) game?.Apply(false, false, false); } catch { }
            log.Write("exit, game flags restored");
        }

        static void Say(string text, bool interrupt = false)
        {
            Console.WriteLine(text);
            log.Write("say: " + text);
            Speech.Say(text, interrupt);
        }
    }

    sealed class Game
    {
        readonly Process proc;
        readonly IntPtr handle;
        readonly Log log;
        readonly long gmPtrAddr, mutekiAddr, eyeAddr, weaponsAddr;
        public readonly bool SpeechQueueAvailable;

        // What the trainer changed, so turning a cheat off puts the game back as it was.
        bool mutekiSet, eyeSet;
        int eyeOriginal;
        short[] ammoHold, loadedHold;

        Game(Process p, IntPtr h, Log l, long gm, long muteki, long eye, long weapons, bool queue)
        {
            proc = p; handle = h; log = l; gmPtrAddr = gm; mutekiAddr = muteki; eyeAddr = eye; weaponsAddr = weapons;
            SpeechQueueAvailable = queue;
        }

        public bool HasExited
        {
            get { try { return proc.HasExited; } catch { return true; } }
        }

        public static Game TryAttach(Log log, out string why)
        {
            why = "Waiting for MGS Delta to start.";
            Process p = Process.GetProcessesByName("MGSDelta-Win64-Shipping").FirstOrDefault();
            if (p == null) return null;
            IntPtr h = Native.OpenProcess(Native.PROCESS_VM_READ | Native.PROCESS_VM_WRITE | Native.PROCESS_VM_OPERATION |
                                          Native.PROCESS_QUERY_INFORMATION | Native.SYNCHRONIZE, false, p.Id);
            if (h == IntPtr.Zero)
            {
                why = "Cannot open the game. If it runs as administrator, run the trainer as administrator too.";
                log.Write("OpenProcess failed " + Marshal.GetLastWin32Error());
                return null;
            }
            long baseAddr;
            string exePath;
            try { baseAddr = p.MainModule.BaseAddress.ToInt64(); exePath = p.MainModule.FileName; }
            catch (Exception ex) { log.Write("main module: " + ex.Message); Native.CloseHandle(h); return null; }

            var mem = new Mem(h);
            // The game unpacks a moment after its window appears; wait until the code is readable.
            if (!mem.TryFindText(baseAddr, out long textStart, out int textSize))
            {
                Native.CloseHandle(h);
                return null;
            }
            log.Write($"attached pid {p.Id} base {baseAddr:X} .text {textStart:X}+{textSize:X}");

            var sigs = new Dictionary<string, Sig>
            {
                // mov rax,[rip+GM] ; movsx eax,word [rax+7B4h] ; ret  (GetGMPlayerLifeSafe)
                ["life"] = new Sig("48 8B 05 ?? ?? ?? ?? 0F BF 80 B4 07 00 00 C3", 3, 7),
                // mov edx,[rip+flags] ; test dl,3 ; jne  (damage is skipped while invincible)
                ["invincible"] = new Sig("8B 15 ?? ?? ?? ?? F6 C2 03 0F 85", 2, 6),
                // cmp dword [rip+eye],0 ; jne ... ; mov ecx,96h  (guard sight check)
                ["invisible"] = new Sig("83 3D ?? ?? ?? ?? 00 0F 85 ?? ?? ?? ?? B9 96 00 00 00", 2, 7),
                // lea r15,[rip+table] ; lea rax,[r15+168h]  (weapon info command)
                ["ammo"] = new Sig("4C 8D 3D ?? ?? ?? ?? 49 8D 87 68 01 00 00", 3, 7),
            };
            var found = mem.Scan(textStart, textSize, sigs.Values.ToArray());
            var missing = sigs.Where(kv => !found.ContainsKey(kv.Value)).Select(kv => kv.Key).ToList();
            if (missing.Count > 0)
            {
                why = "This game version is not supported: cannot find " + string.Join(", ", missing) + ".";
                log.Write(why);
                Native.CloseHandle(h);
                return null;
            }
            long Resolve(string k)
            {
                Sig s = sigs[k];
                long at = found[s];
                int disp = mem.ReadInt32(at + s.DispOffset);
                return at + s.NextInsn + disp;
            }
            long gm = Resolve("life"), muteki = Resolve("invincible"), eye = Resolve("invisible"), weapons = Resolve("ammo") + 0x168;
            log.Write($"GM ptr at {gm:X} (+{gm - baseAddr:X}), flags {muteki:X} (+{muteki - baseAddr:X}), eye {eye:X} (+{eye - baseAddr:X}), weapons {weapons:X} (+{weapons - baseAddr:X})");

            string queueDll = Path.Combine(Path.GetDirectoryName(exePath) ?? "", "ue4ss", "Mods", "MGSDeltaA11y", "dlls", "mgsd_speech.dll");
            return new Game(p, h, log, gm, muteki, eye, weapons, File.Exists(queueDll));
        }

        public bool IsForeground()
        {
            IntPtr w = Native.GetForegroundWindow();
            if (w == IntPtr.Zero) return false;
            Native.GetWindowThreadProcessId(w, out uint pid);
            return pid == proc.Id || pid == Process.GetCurrentProcess().Id;
        }

        public void StartAmmoFreeze()
        {
            ammoHold = null;
            loadedHold = null;
            var mem = new Mem(handle);
            byte[] table = mem.Read(weaponsAddr, WeaponCountBytes);
            if (table == null) return;
            var sb = new StringBuilder("weapon table at start:");
            for (int i = 0; i < WeaponCountI; i++)
            {
                int o = i * 0x58;
                short a = BitConverter.ToInt16(table, o + 0x28), b = BitConverter.ToInt16(table, o + 0x2A),
                      c = BitConverter.ToInt16(table, o + 0x2C), d = BitConverter.ToInt16(table, o + 0x2E);
                uint fl = BitConverter.ToUInt32(table, o + 0x24);
                if (a != 0 || b != 0 || c != 0 || d != 0) sb.Append($" [{i:X2} f={fl:X} {a}/{b} {c}/{d}]");
            }
            log.Write(sb.ToString());
        }

        const int WeaponCountI = 0x83;
        const int WeaponCountBytes = 0x83 * 0x58;

        public void Apply(bool invincible, bool ammo, bool invisible)
        {
            var mem = new Mem(handle);

            // Invincible: debug flag bit 0, and life topped up.
            int flags = mem.ReadInt32(mutekiAddr);
            if (invincible)
            {
                if ((flags & 1) == 0) { mem.WriteInt32(mutekiAddr, flags | 1); mutekiSet = true; }
                long gm = mem.ReadInt64(gmPtrAddr);
                if (gm > 0x10000)
                {
                    short life = mem.ReadInt16(gm + 0x7B4), max = mem.ReadInt16(gm + 0x7B6);
                    if (life > 0 && max > 0 && life < max) mem.WriteInt16(gm + 0x7B4, max);
                }
            }
            else if (mutekiSet)
            {
                mem.WriteInt32(mutekiAddr, flags & ~1);
                mutekiSet = false;
            }

            // Invisible: guards' eyes off.
            if (invisible)
            {
                int eye = mem.ReadInt32(eyeAddr);
                if (!eyeSet) { eyeOriginal = eye; eyeSet = true; }
                if (eye == 0) mem.WriteInt32(eyeAddr, 1);
            }
            else if (eyeSet)
            {
                mem.WriteInt32(eyeAddr, eyeOriginal);
                eyeSet = false;
            }

            // Infinite ammo: hold every weapon's ammo and loaded rounds at the highest seen.
            if (ammo)
            {
                byte[] table = mem.Read(weaponsAddr, WeaponCountBytes);
                if (table == null) return;
                if (ammoHold == null)
                {
                    ammoHold = new short[WeaponCountI];
                    loadedHold = new short[WeaponCountI];
                    for (int i = 0; i < WeaponCountI; i++)
                    {
                        ammoHold[i] = BitConverter.ToInt16(table, i * 0x58 + 0x28);
                        loadedHold[i] = BitConverter.ToInt16(table, i * 0x58 + 0x2C);
                    }
                }
                for (int i = 0; i < WeaponCountI; i++)
                {
                    long e = weaponsAddr + i * 0x58;
                    short a = BitConverter.ToInt16(table, i * 0x58 + 0x28);
                    short l = BitConverter.ToInt16(table, i * 0x58 + 0x2C);
                    Hold(mem, e + 0x28, a, ref ammoHold[i]);
                    Hold(mem, e + 0x2C, l, ref loadedHold[i]);
                }
            }
            else ammoHold = loadedHold = null;
        }

        // Raises the hold when the game raises the value (pickups, reloads); puts back a drop.
        // A negative value means the game took the weapon away, so it is let go.
        static void Hold(Mem mem, long addr, short now, ref short hold)
        {
            if (now < 0 || hold < 0) { hold = now; return; }
            if (now > hold) { hold = now; return; }
            if (now < hold) mem.WriteInt16(addr, hold);
        }
    }

    sealed class Sig
    {
        public readonly byte[] Bytes;
        public readonly bool[] Wild;
        public readonly int DispOffset, NextInsn;
        public Sig(string pattern, int dispOffset, int nextInsn)
        {
            var parts = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Bytes = parts.Select(p => p == "??" ? (byte)0 : Convert.ToByte(p, 16)).ToArray();
            Wild = parts.Select(p => p == "??").ToArray();
            DispOffset = dispOffset;
            NextInsn = nextInsn;
        }
        public bool MatchAt(byte[] buf, int i)
        {
            for (int k = 0; k < Bytes.Length; k++)
                if (!Wild[k] && buf[i + k] != Bytes[k]) return false;
            return true;
        }
    }

    sealed class Mem
    {
        readonly IntPtr h;
        public Mem(IntPtr handle) { h = handle; }

        public byte[] Read(long addr, int size)
        {
            var buf = new byte[size];
            return Native.ReadProcessMemory(h, (IntPtr)addr, buf, (IntPtr)size, out IntPtr got) && (long)got == size ? buf : null;
        }
        public short ReadInt16(long a) { var b = Read(a, 2); return b == null ? (short)0 : BitConverter.ToInt16(b, 0); }
        public int ReadInt32(long a) { var b = Read(a, 4); return b == null ? 0 : BitConverter.ToInt32(b, 0); }
        public long ReadInt64(long a) { var b = Read(a, 8); return b == null ? 0 : BitConverter.ToInt64(b, 0); }
        public void WriteInt16(long a, short v) => Write(a, BitConverter.GetBytes(v));
        public void WriteInt32(long a, int v) => Write(a, BitConverter.GetBytes(v));
        void Write(long a, byte[] b) => Native.WriteProcessMemory(h, (IntPtr)a, b, (IntPtr)b.Length, out _);

        // Finds the .text section from the PE headers in the game's memory.
        public bool TryFindText(long baseAddr, out long start, out int size)
        {
            start = 0; size = 0;
            byte[] hdr = Read(baseAddr, 0x1000);
            if (hdr == null || hdr[0] != 'M' || hdr[1] != 'Z') return false;
            int pe = BitConverter.ToInt32(hdr, 0x3C);
            int nsec = BitConverter.ToUInt16(hdr, pe + 6);
            int optSize = BitConverter.ToUInt16(hdr, pe + 20);
            int sec = pe + 24 + optSize;
            for (int i = 0; i < nsec; i++, sec += 40)
            {
                string name = Encoding.ASCII.GetString(hdr, sec, 8).TrimEnd('\0');
                if (name != ".text") continue;
                size = BitConverter.ToInt32(hdr, sec + 8);
                start = baseAddr + BitConverter.ToUInt32(hdr, sec + 12);
                return size > 0;
            }
            return false;
        }

        public Dictionary<Sig, long> Scan(long start, int size, Sig[] sigs)
        {
            var found = new Dictionary<Sig, long>();
            const int Chunk = 16 * 1024 * 1024;
            int overlap = sigs.Max(s => s.Bytes.Length);
            for (long off = 0; off < size && found.Count < sigs.Length; off += Chunk)
            {
                int len = (int)Math.Min(Chunk + overlap, size - off);
                byte[] buf = Read(start + off, len);
                if (buf == null) continue;
                foreach (var s in sigs)
                {
                    if (found.ContainsKey(s)) continue;
                    byte first = s.Bytes[0];
                    int end = len - s.Bytes.Length;
                    for (int i = Array.IndexOf(buf, first, 0, end + 1); i >= 0 && i <= end; i = Array.IndexOf(buf, first, i + 1, end - i))
                    {
                        if (s.MatchAt(buf, i)) { found[s] = start + off + i; break; }
                        if (i + 1 > end) break;
                    }
                }
            }
            return found;
        }
    }

    sealed class Hotkeys
    {
        public const int VK_NUMPAD1 = 0x61, VK_NUMPAD2 = 0x62, VK_NUMPAD3 = 0x63;
        readonly HashSet<int> down = new HashSet<int>();
        public bool Pressed(int vk)
        {
            bool isDown = (Native.GetAsyncKeyState(vk) & 0x8000) != 0;
            if (isDown) return down.Add(vk);
            down.Remove(vk);
            return false;
        }
        public void Reset()
        {
            foreach (int vk in new[] { VK_NUMPAD1, VK_NUMPAD2, VK_NUMPAD3 })
                if ((Native.GetAsyncKeyState(vk) & 0x8000) != 0) down.Add(vk); else down.Remove(vk);
        }
    }

    // Speaks through the MGS Delta accessibility mod's queue when it is installed (same voice as the
    // rest of the game), otherwise through Windows SAPI.
    static class Speech
    {
        static readonly string QueuePath = Path.Combine(Path.GetTempPath(), "mgsd_a11y_speech.queue");
        static bool useQueue;
        static dynamic sapi;
        static Log log;

        public static void Init(Log l)
        {
            log = l;
            try
            {
                Type t = Type.GetTypeFromProgID("SAPI.SpVoice");
                if (t != null) sapi = Activator.CreateInstance(t);
            }
            catch (Exception ex) { log.Write("SAPI unavailable: " + ex.Message); }
        }

        public static void UseGameQueue(bool on) => useQueue = on;

        public static void Say(string text, bool interrupt)
        {
            if (useQueue)
            {
                try
                {
                    using var fs = new FileStream(QueuePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    byte[] b = Encoding.UTF8.GetBytes((interrupt ? "\u0001" : "") + text + "\n");
                    fs.Write(b, 0, b.Length);
                    return;
                }
                catch (Exception ex) { log.Write("queue write failed: " + ex.Message); }
            }
            try { sapi?.Speak(text, interrupt ? 3 : 1); } catch (Exception ex) { log.Write("SAPI speak failed: " + ex.Message); }
        }
    }

    sealed class Log
    {
        readonly string path;
        public Log(string p) { path = p; try { File.WriteAllText(p, ""); } catch { } }
        public void Write(string s)
        {
            try { File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff ") + s + Environment.NewLine); } catch { }
        }
    }

    static class Native
    {
        public const uint PROCESS_VM_READ = 0x10, PROCESS_VM_WRITE = 0x20, PROCESS_VM_OPERATION = 0x8,
                          PROCESS_QUERY_INFORMATION = 0x400, SYNCHRONIZE = 0x100000;
        [DllImport("kernel32", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32", SetLastError = true)]
        public static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
        [DllImport("kernel32", SetLastError = true)]
        public static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr written);
        [DllImport("user32")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32")] public static extern uint GetWindowThreadProcessId(IntPtr w, out uint pid);
    }
}
