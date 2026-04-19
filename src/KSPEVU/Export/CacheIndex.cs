using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace KSPEVU.Export
{
    /// <summary>
    /// Tiny key-value store mapping vessel Guid → most recent structural
    /// hash for that vessel, persisted as JSON next to the cache folder.
    ///
    /// Format (hand-rolled because Unity's JsonUtility doesn't love
    /// dictionaries):
    ///
    /// <code>
    /// {
    ///   "5f3e8a2c-...": {"hash": "ab47c9...", "exportedAt": 1713456789, "vesselName": "Kerbal-X"},
    ///   ...
    /// }
    /// </code>
    ///
    /// Read on plugin start, written after each new export. The on-disk
    /// file is the source of truth between game sessions; the in-memory
    /// dictionary is a reflection of it.
    /// </summary>
    public class CacheIndex
    {
        public class Entry
        {
            public string Hash;
            public long ExportedAt;
            public string VesselName;
        }

        private readonly string _path;
        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();

        public CacheIndex(string path)
        {
            _path = path ?? throw new ArgumentNullException(nameof(path));
            Load();
        }

        public Entry Get(string vesselId)
        {
            return _entries.TryGetValue(vesselId, out var e) ? e : null;
        }

        public void Put(string vesselId, string hash, string vesselName)
        {
            _entries[vesselId] = new Entry
            {
                Hash = hash,
                ExportedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                VesselName = vesselName,
            };
            Save();
        }

        // ─── Persistence ────────────────────────────────────────────

        private void Load()
        {
            if (!File.Exists(_path)) return;
            try
            {
                string raw = File.ReadAllText(_path);
                ParseInto(raw, _entries);
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"{KSPEVUPlugin.LogPrefix} CacheIndex load failed for '{_path}': {ex.Message}. Starting empty.");
                _entries.Clear();
            }
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                File.WriteAllText(_path, Serialize(_entries));
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"{KSPEVUPlugin.LogPrefix} CacheIndex save failed for '{_path}': {ex.Message}");
            }
        }

        // Hand-rolled JSON serialiser tailored to this fixed shape.
        // Avoids pulling in Newtonsoft.Json just for this file.
        private static string Serialize(Dictionary<string, Entry> entries)
        {
            var sb = new StringBuilder();
            sb.Append("{");
            bool first = true;
            foreach (var kvp in entries)
            {
                if (!first) sb.Append(",");
                first = false;
                sb.Append("\"").Append(JsonEscape(kvp.Key)).Append("\":")
                  .Append("{\"hash\":\"").Append(JsonEscape(kvp.Value.Hash))
                  .Append("\",\"exportedAt\":").Append(kvp.Value.ExportedAt)
                  .Append(",\"vesselName\":\"").Append(JsonEscape(kvp.Value.VesselName ?? ""))
                  .Append("\"}");
            }
            sb.Append("}");
            return sb.ToString();
        }

        // Hand-rolled JSON parser tailored to the Serialize output.
        // Tolerant: anything we don't recognise gets skipped.
        private static void ParseInto(string raw, Dictionary<string, Entry> dst)
        {
            dst.Clear();
            if (string.IsNullOrEmpty(raw)) return;
            int i = SkipWs(raw, 0);
            if (i >= raw.Length || raw[i] != '{') return;
            i++;

            while (i < raw.Length)
            {
                i = SkipWs(raw, i);
                if (i < raw.Length && raw[i] == '}') break;

                string key = ReadString(raw, ref i);
                i = SkipWs(raw, i);
                if (i >= raw.Length || raw[i] != ':') return;
                i++;
                i = SkipWs(raw, i);
                if (i >= raw.Length || raw[i] != '{') return;
                i++;

                string hash = null;
                long exportedAt = 0;
                string vesselName = "";
                while (i < raw.Length)
                {
                    i = SkipWs(raw, i);
                    if (i < raw.Length && raw[i] == '}') { i++; break; }
                    string field = ReadString(raw, ref i);
                    i = SkipWs(raw, i);
                    if (i < raw.Length && raw[i] == ':') i++;
                    i = SkipWs(raw, i);
                    if (i < raw.Length && raw[i] == '"')
                    {
                        string val = ReadString(raw, ref i);
                        if (field == "hash") hash = val;
                        else if (field == "vesselName") vesselName = val;
                    }
                    else
                    {
                        // number
                        int start = i;
                        while (i < raw.Length && (char.IsDigit(raw[i]) || raw[i] == '-')) i++;
                        long.TryParse(raw.Substring(start, i - start), out long n);
                        if (field == "exportedAt") exportedAt = n;
                    }
                    i = SkipWs(raw, i);
                    if (i < raw.Length && raw[i] == ',') { i++; continue; }
                }

                if (!string.IsNullOrEmpty(hash))
                    dst[key] = new Entry { Hash = hash, ExportedAt = exportedAt, VesselName = vesselName };

                i = SkipWs(raw, i);
                if (i < raw.Length && raw[i] == ',') { i++; continue; }
            }
        }

        private static int SkipWs(string s, int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            return i;
        }

        private static string ReadString(string s, ref int i)
        {
            if (i >= s.Length || s[i] != '"') return "";
            i++;
            var sb = new StringBuilder();
            while (i < s.Length && s[i] != '"')
            {
                if (s[i] == '\\' && i + 1 < s.Length) { sb.Append(s[i + 1]); i += 2; }
                else { sb.Append(s[i]); i++; }
            }
            if (i < s.Length) i++;
            return sb.ToString();
        }

        private static string JsonEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }
    }
}
