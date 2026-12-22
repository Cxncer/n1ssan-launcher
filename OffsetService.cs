using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace n1ssan_launcher
{
    internal sealed class OffsetServiceException : Exception
    {
        public string Code { get; }

        public OffsetServiceException(string code, string message)
            : base(message)
        {
            Code = code;
        }
    }

    internal enum OffsetEntryStatus
    {
        Match,
        Moved,
        Missing,
        New
    }

    internal enum OffsetConfidence
    {
        High,
        Medium,
        Low,
        None
    }

    internal sealed class OffsetEntryResult
    {
        public string Name { get; init; } = string.Empty;
        public string Module { get; init; } = string.Empty;
        public OffsetEntryStatus Status { get; init; }
        public ulong? StoredRva { get; init; }
        public ulong? FoundRva { get; init; }
        public OffsetConfidence Confidence { get; init; }
        public string Validation { get; init; } = string.Empty;

        internal bool Trusted =>
            Confidence == OffsetConfidence.High ||
            Confidence == OffsetConfidence.Medium;

        internal bool NeedsUpdate => Status != OffsetEntryStatus.Match;

        internal string ConfidenceLabel => Confidence switch
        {
            OffsetConfidence.High => "high",
            OffsetConfidence.Medium => "medium",
            OffsetConfidence.Low => "low",
            _ => "none"
        };
    }

    internal sealed class OffsetScanReport
    {
        public List<OffsetEntryResult> Entries { get; init; } = new();
        public int Total { get; init; }
        public int Moved { get; init; }
        public int Missing { get; init; }
        public int NewCount { get; init; }
        public string DatasetPath { get; init; } = string.Empty;
        public string DatasetVersion { get; init; } = string.Empty;
        public string ScannedAt { get; init; } = string.Empty;

        public bool NeedsUpdate => Entries.Any(entry => entry.NeedsUpdate);

        public IEnumerable<OffsetEntryResult> ChangedEntries
            => Entries.Where(entry => entry.NeedsUpdate);
    }

    internal sealed class OffsetApplyReport
    {
        public string DatasetPath { get; init; } = string.Empty;
        public string? BackupPath { get; init; }
        public string DatasetVersion { get; init; } = string.Empty;
        public List<string> Changed { get; init; } = new();
        public List<string> Blocked { get; init; } = new();
        public string UpdatedAt { get; init; } = string.Empty;
    }

    /// <summary>
    /// C# port of N1ssan Sync (Operation Apex): reads the signature dataset,
    /// scans a live client.dll through ReadProcessMemory, validates the target
    /// global, and writes verified RVAs back into data/offsets.json.
    /// </summary>
    internal static class OffsetService
    {
        private const string GameExe = "cs2.exe";
        private const string ClientModule = "client.dll";
        private const string DatasetName = "n1ssan-offsets";
        private const int SchemaVersion = 1;

        private const uint ProcessVmRead = 0x0010;
        private const uint ProcessQueryInformation = 0x0400;
        private const uint Th32CsSnapModule = 0x00000008;
        private const uint Th32CsSnapModule32 = 0x00000010;

        private static readonly IntPtr InvalidHandleValue = new(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ModuleEntry32
        {
            public uint Size;
            public uint ModuleId;
            public uint ProcessId;
            public uint GlobalCountUsage;
            public uint ProcessCountUsage;
            public IntPtr BaseAddress;
            public uint BaseSize;
            public IntPtr ModuleHandle;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string ModuleName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ExePath;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Module32FirstW(IntPtr snapshot, ref ModuleEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Module32NextW(IntPtr snapshot, ref ModuleEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReadProcessMemory(
            IntPtr process,
            IntPtr baseAddress,
            [Out] byte[] buffer,
            int size,
            out IntPtr bytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private sealed class DatasetDocument
        {
            [JsonPropertyName("schemaVersion")]
            public int SchemaVersion { get; set; }

            [JsonPropertyName("dataset")]
            public string Dataset { get; set; } = DatasetName;

            [JsonPropertyName("version")]
            public string Version { get; set; } = string.Empty;

            [JsonPropertyName("updatedAt")]
            public string UpdatedAt { get; set; } = string.Empty;

            [JsonPropertyName("note")]
            public string? Note { get; set; }

            [JsonPropertyName("entries")]
            public List<DatasetEntry> Entries { get; set; } = new();
        }

        private sealed class DatasetEntry
        {
            [JsonPropertyName("name")]
            public string Name { get; set; } = string.Empty;

            [JsonPropertyName("module")]
            public string Module { get; set; } = ClientModule;

            [JsonPropertyName("pattern")]
            public string Pattern { get; set; } = string.Empty;

            [JsonPropertyName("displacement")]
            public uint Displacement { get; set; }

            [JsonPropertyName("rva")]
            public ulong? Rva { get; set; }

            [JsonPropertyName("confidence")]
            public string? Confidence { get; set; }

            [JsonPropertyName("verifiedAt")]
            public string? VerifiedAt { get; set; }
        }

        private sealed class Pattern
        {
            private readonly byte[] _bytes;
            private readonly bool[] _wildcards;
            private readonly int _anchorIndex;
            private readonly byte _anchorValue;

            private Pattern(byte[] bytes, bool[] wildcards, int anchorIndex, byte anchorValue)
            {
                _bytes = bytes;
                _wildcards = wildcards;
                _anchorIndex = anchorIndex;
                _anchorValue = anchorValue;
            }

            public int Length => _bytes.Length;

            public static Pattern Parse(string text)
            {
                var bytes = new List<byte>();
                var wildcards = new List<bool>();

                foreach (string token in text.Split(
                    (char[]?)null,
                    StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token == "?" || token == "??")
                    {
                        bytes.Add(0);
                        wildcards.Add(true);
                        continue;
                    }

                    if (!byte.TryParse(
                            token,
                            System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out byte value))
                    {
                        throw new FormatException($"invalid pattern byte '{token}'");
                    }

                    bytes.Add(value);
                    wildcards.Add(false);
                }

                if (bytes.Count == 0)
                    throw new FormatException("empty pattern");

                int anchorIndex = wildcards.FindIndex(wildcard => !wildcard);
                if (anchorIndex < 0)
                    throw new FormatException("pattern has no fixed byte");

                return new Pattern(
                    bytes.ToArray(),
                    wildcards.ToArray(),
                    anchorIndex,
                    bytes[anchorIndex]);
            }

            public int? Find(byte[] module)
            {
                int lastStart = module.Length - _bytes.Length;
                if (lastStart < 0)
                    return null;

                int searchFrom = _anchorIndex;

                while (searchFrom <= lastStart + _anchorIndex)
                {
                    int found = Array.IndexOf(module, _anchorValue, searchFrom);
                    if (found < 0 || found > lastStart + _anchorIndex)
                        return null;

                    int start = found - _anchorIndex;
                    bool matched = true;

                    for (int index = 0; index < _bytes.Length; index++)
                    {
                        if (_wildcards[index])
                            continue;

                        if (module[start + index] != _bytes[index])
                        {
                            matched = false;
                            break;
                        }
                    }

                    if (matched)
                        return start;

                    searchFrom = found + 1;
                }

                return null;
            }
        }

        /// <summary>
        /// Scans the live CS2 client.dll, or returns null when the game or
        /// client.dll is not available yet (the dashboard keeps waiting).
        /// </summary>
        public static OffsetScanReport? TryScanLive()
        {
            try
            {
                return Scan();
            }
            catch (OffsetServiceException ex)
                when (ex.Code == "E_OFFSETS_NO_GAME" || ex.Code == "E_OFFSETS_NO_MODULE")
            {
                StartupDiagnostics.Write("[Offsets] Scan skipped: " + ex.Message);
                return null;
            }
        }

        public static OffsetScanReport Scan()
        {
            string datasetPath = ResolveDatasetPath();
            DatasetDocument dataset = LoadDataset(datasetPath);

            Cs2Instance? instance = Cs2Process.SelectPreferred();
            if (instance == null)
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_NO_GAME",
                    "cs2.exe is not running. Start the game, then check again.");
            }

            if (!TryFindModule(instance.Pid, ClientModule, out IntPtr moduleBase, out uint moduleSize))
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_NO_MODULE",
                    "client.dll is not loaded yet. Wait until CS2 reaches the main menu.");
            }

            byte[] module = ReadModule(instance.Pid, moduleBase, moduleSize);

            var entries = new List<OffsetEntryResult>(dataset.Entries.Count);
            foreach (DatasetEntry entry in dataset.Entries)
            {
                entries.Add(ScanEntry(module, entry));
            }

            int resolved = entries.Count(item => item.FoundRva.HasValue);
            if (resolved == 0)
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_SCAN_EMPTY",
                    "None of the dataset signatures matched client.dll. The patterns themselves are outdated and need new signatures, not new offsets.");
            }

            return new OffsetScanReport
            {
                Entries = entries,
                Total = entries.Count,
                Moved = entries.Count(item => item.Status == OffsetEntryStatus.Moved),
                Missing = entries.Count(item => item.Status == OffsetEntryStatus.Missing),
                NewCount = entries.Count(item => item.Status == OffsetEntryStatus.New),
                DatasetVersion = dataset.Version,
                DatasetPath = datasetPath,
                ScannedAt = NowIso8601()
            };
        }

        public static OffsetApplyReport Apply(OffsetScanReport report)
        {
            if (report == null || string.IsNullOrWhiteSpace(report.DatasetPath))
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_SCAN_EMPTY",
                    "Run the offset check before updating; there is no verified scan to apply.");
            }

            string path = report.DatasetPath;
            DatasetDocument dataset = LoadDataset(path);
            var changed = new List<string>();
            var blocked = new List<string>();
            string verifiedAt = NowIso8601();

            foreach (DatasetEntry entry in dataset.Entries)
            {
                OffsetEntryResult? result = report.Entries.FirstOrDefault(item => item.Name == entry.Name);

                if (result == null)
                    continue;

                if (result.Status != OffsetEntryStatus.Moved &&
                    result.Status != OffsetEntryStatus.New)
                {
                    continue;
                }

                if (!result.FoundRva.HasValue)
                    continue;

                if (!result.Trusted)
                {
                    blocked.Add(entry.Name);
                    continue;
                }

                ulong found = result.FoundRva.Value;
                if (entry.Rva != found)
                {
                    entry.Rva = found;
                    entry.Confidence = result.ConfidenceLabel;
                    entry.VerifiedAt = verifiedAt;
                    changed.Add(entry.Name);
                }
            }

            string? backupPath = null;

            if (changed.Count > 0)
            {
                BumpVersion(dataset);
                dataset.UpdatedAt = NowIso8601();
                backupPath = SaveDataset(dataset, path);
            }

            return new OffsetApplyReport
            {
                DatasetPath = path,
                BackupPath = backupPath,
                DatasetVersion = dataset.Version,
                Changed = changed,
                Blocked = blocked,
                UpdatedAt = dataset.UpdatedAt
            };
        }

        // ---------------------------------------------------------------- dataset

        public static string ResolveDatasetPath()
        {
            string? configured = Environment.GetEnvironmentVariable("N1SSAN_APEX_DATASET");
            if (!string.IsNullOrWhiteSpace(configured))
            {
                if (File.Exists(configured))
                    return Path.GetFullPath(configured);

                throw new OffsetServiceException(
                    "E_OFFSETS_DATASET",
                    "N1SSAN_APEX_DATASET points at a missing file: " + configured);
            }

            string baseDirectory = Path.GetFullPath(AppContext.BaseDirectory);
            string[] probeNames = { "offsets.json", "data/offsets.json", "resources/offsets.json", "definitions/offsets.json" };

            DirectoryInfo? directory = new(baseDirectory);
            for (int depth = 0; directory != null && depth < 6; depth++, directory = directory.Parent)
            {
                foreach (string relative in probeNames)
                {
                    string candidate = Path.Combine(
                        directory.FullName,
                        relative.Replace('/', Path.DirectorySeparatorChar));

                    if (File.Exists(candidate))
                        return candidate;
                }
            }

            // Development layout: the dataset lives in n1ssan-apex\definitions.
            directory = new DirectoryInfo(baseDirectory);
            for (int depth = 0; directory != null && depth < 10; depth++, directory = directory.Parent)
            {
                foreach (string relative in new[]
                {
                    "n1ssan-apex/definitions/offsets.json",
                    "development/n1ssan-apex/definitions/offsets.json"
                })
                {
                    string candidate = Path.Combine(
                        directory.FullName,
                        relative.Replace('/', Path.DirectorySeparatorChar));

                    if (File.Exists(candidate))
                        return candidate;
                }
            }

            throw new OffsetServiceException(
                "E_OFFSETS_DATASET",
                "offsets.json was not found beside the launcher or in definitions/.");
        }

        private static DatasetDocument LoadDataset(string path)
        {
            string raw;
            try
            {
                raw = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_DATASET",
                    $"Cannot read {path}: {ex.Message}");
            }

            DatasetDocument? dataset;
            try
            {
                dataset = JsonSerializer.Deserialize<DatasetDocument>(raw, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_DATASET",
                    $"{path} is not a valid offset dataset: {ex.Message}");
            }

            if (dataset == null)
                throw new OffsetServiceException("E_OFFSETS_DATASET", $"{path} is empty.");

            if (dataset.SchemaVersion != SchemaVersion)
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_DATASET",
                    $"Dataset schema version {dataset.SchemaVersion} is not supported (expected {SchemaVersion}).");
            }

            if (!string.Equals(dataset.Dataset, DatasetName, StringComparison.Ordinal))
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_DATASET",
                    $"{path} is dataset '{dataset.Dataset}', not '{DatasetName}'.");
            }

            if (dataset.Entries.Count == 0)
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_DATASET",
                    $"{path} contains no offset entries.");
            }

            return dataset;
        }

        private static string? SaveDataset(DatasetDocument dataset, string path)
        {
            string? backup = null;

            try
            {
                if (File.Exists(path))
                {
                    backup = path + ".bak";
                    File.Copy(path, backup, overwrite: true);
                }

                string json = JsonSerializer.Serialize(dataset, JsonOptions).Replace("\r\n", "\n") + "\n";
                File.WriteAllText(path, json);
            }
            catch (Exception ex)
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_WRITE",
                    $"Cannot write {path}: {ex.Message}");
            }

            return backup;
        }

        private static void BumpVersion(DatasetDocument dataset)
        {
            int dot = dataset.Version.LastIndexOf('.');
            string head = dot >= 0 ? dataset.Version[..dot] : string.Empty;
            string tail = dot >= 0 ? dataset.Version[(dot + 1)..] : dataset.Version;

            if (uint.TryParse(tail, out uint revision))
                dataset.Version = $"{head}.{revision + 1}";
            else
                dataset.Version += ".1";
        }

        // ---------------------------------------------------------------- scanning

        private static OffsetEntryResult ScanEntry(byte[] module, DatasetEntry entry)
        {
            Pattern pattern;
            try
            {
                pattern = Pattern.Parse(entry.Pattern);
            }
            catch (FormatException ex)
            {
                return new OffsetEntryResult
                {
                    Name = entry.Name,
                    Module = entry.Module,
                    Status = OffsetEntryStatus.Missing,
                    StoredRva = entry.Rva,
                    FoundRva = null,
                    Confidence = OffsetConfidence.None,
                    Validation = $"The dataset pattern is invalid: {ex.Message}"
                };
            }

            ulong? found = pattern.Find(module) is int offset
                ? ResolveRip32(module, offset, entry.Displacement)
                : null;

            (OffsetConfidence confidence, string validation) = ValidateGlobal(module, found);

            OffsetEntryStatus status = found switch
            {
                null => OffsetEntryStatus.Missing,
                _ when entry.Rva == null => OffsetEntryStatus.New,
                _ when found == entry.Rva => OffsetEntryStatus.Match,
                _ => OffsetEntryStatus.Moved
            };

            return new OffsetEntryResult
            {
                Name = entry.Name,
                Module = entry.Module,
                Status = status,
                StoredRva = entry.Rva,
                FoundRva = found,
                Confidence = confidence,
                Validation = validation
            };
        }

        private static ulong? ResolveRip32(byte[] module, int matchOffset, uint displacement)
        {
            long start = matchOffset + (long)displacement;
            if (start < 0 || start + 4 > module.Length)
                return null;

            int rel = BitConverter.ToInt32(module, (int)start);
            long next = matchOffset + (long)displacement + 4;
            long target = next + rel;

            if (target < 0 || target >= module.Length)
                return null;

            return (ulong)target;
        }

        private static (OffsetConfidence Confidence, string Validation) ValidateGlobal(byte[] module, ulong? rva)
        {
            if (!rva.HasValue)
                return (OffsetConfidence.None, "No address was resolved from the signature.");

            if (rva.Value > int.MaxValue)
                return (OffsetConfidence.Low, "The resolved address does not fit the module.");

            int start = (int)rva.Value;
            if (start + 8 > module.Length)
                return (OffsetConfidence.Low, "The resolved address is outside client.dll.");

            ulong pointer = BitConverter.ToUInt64(module, start);

            if (pointer == 0)
                return (OffsetConfidence.Low, "The global at this address is null.");

            if (pointer < 0x1_0000 || pointer > 0x0000_7FFF_FFFF_FFFF)
                return (OffsetConfidence.Low, "The global does not hold a user-mode pointer.");

            if (pointer % 16 == 0)
                return (OffsetConfidence.High, $"Global holds an aligned pointer (0x{pointer:X}).");

            return (OffsetConfidence.Medium, $"Global holds a pointer (0x{pointer:X}) that is not 16-byte aligned.");
        }

        private static bool TryFindModule(int pid, string moduleName, out IntPtr baseAddress, out uint moduleSize)
        {
            baseAddress = IntPtr.Zero;
            moduleSize = 0;

            IntPtr snapshot = CreateToolhelp32Snapshot(Th32CsSnapModule | Th32CsSnapModule32, (uint)pid);
            if (snapshot == InvalidHandleValue || snapshot == IntPtr.Zero)
                return false;

            try
            {
                var entry = new ModuleEntry32 { Size = (uint)Marshal.SizeOf<ModuleEntry32>() };
                if (!Module32FirstW(snapshot, ref entry))
                    return false;

                do
                {
                    if (string.Equals(entry.ModuleName, moduleName, StringComparison.OrdinalIgnoreCase))
                    {
                        baseAddress = entry.BaseAddress;
                        moduleSize = entry.BaseSize;
                        return baseAddress != IntPtr.Zero && moduleSize > 0;
                    }
                } while (Module32NextW(snapshot, ref entry));

                return false;
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }

        private static byte[] ReadModule(int pid, IntPtr baseAddress, uint size)
        {
            if (size == 0 || size > int.MaxValue)
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_NO_MODULE",
                    "client.dll has an unexpected image size.");
            }

            IntPtr process = OpenProcess(
                ProcessVmRead | ProcessQueryInformation,
                false,
                (uint)pid);

            if (process == IntPtr.Zero)
            {
                throw new OffsetServiceException(
                    "E_OFFSETS_NO_MODULE",
                    "client.dll memory could not be read. Try running n1ssan as administrator.");
            }

            try
            {
                var buffer = new byte[size];
                const int chunkSize = 4 * 1024 * 1024;
                int offset = 0;

                while (offset < buffer.Length)
                {
                    int chunk = Math.Min(chunkSize, buffer.Length - offset);
                    var part = new byte[chunk];

                    if (!ReadProcessMemory(
                            process,
                            IntPtr.Add(baseAddress, offset),
                            part,
                            chunk,
                            out _))
                    {
                        throw new OffsetServiceException(
                            "E_OFFSETS_NO_MODULE",
                            "client.dll memory could not be read. Try running n1ssan as administrator.");
                    }

                    Buffer.BlockCopy(part, 0, buffer, offset, chunk);
                    offset += chunk;
                }

                return buffer;
            }
            finally
            {
                CloseHandle(process);
            }
        }

        private static string NowIso8601()
            => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
    }
}
