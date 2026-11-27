using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Unity.Mathematics;
using UnityEngine;

namespace cs2_osm_importer
{
    /// <summary>One OSM line as the city will run it: a loop through the placed stops, in order.</summary>
    internal sealed class TransitLineRecord
    {
        public OsmTransitMode Mode;
        public string Ref = string.Empty;
        public string Name = string.Empty;
        public Color32 Color;
        // World positions of the stops Generate placed, in the order the line serves them; the line runs back from the
        // last to the first.
        public List<float3> Stops = new List<float3>();
    }

    /// <summary>
    /// Keeps the OSM lines between the editor and the city. A map carries no transport lines (they only exist in a city,
    /// and creating them needs the route tool's apply step), so Generate writes the lines it could match to placed stops
    /// to ModsData/cs2_osm_importer/transit, and a new city creates them from the newest file whose stops it has
    /// (OsmCityStartSystem.Transit), like the zoning file (ZoneCells).
    /// </summary>
    internal static class TransitLines
    {
        private const uint FileMagic = 0x4E52544F; // "OTRN"
        private const int FileVersion = 1;

        public static string Folder => Path.Combine(Application.persistentDataPath, "ModsData", Mod.Id, "transit");

        public static string Save(List<TransitLineRecord> lines)
        {
            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, $"transit-{DateTime.Now:yyyyMMdd-HHmmss}.bin");
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                writer.Write(FileMagic);
                writer.Write(FileVersion);
                writer.Write(lines.Count);
                foreach (var line in lines)
                {
                    writer.Write((byte)line.Mode);
                    writer.Write(line.Ref ?? string.Empty);
                    writer.Write(line.Name ?? string.Empty);
                    writer.Write(line.Color.r);
                    writer.Write(line.Color.g);
                    writer.Write(line.Color.b);
                    writer.Write(line.Color.a);
                    writer.Write(line.Stops.Count);
                    foreach (var s in line.Stops)
                    {
                        writer.Write(s.x);
                        writer.Write(s.y);
                        writer.Write(s.z);
                    }
                }
            }
            return path;
        }

        public static List<string> Files() =>
            Directory.Exists(Folder)
                ? Directory.GetFiles(Folder, "transit-*.bin").OrderByDescending(f => File.GetLastWriteTimeUtc(f)).ToList()
                : new List<string>();

        public static List<TransitLineRecord> Load(string path)
        {
            try
            {
                using (var reader = new BinaryReader(File.OpenRead(path)))
                {
                    if (reader.ReadUInt32() != FileMagic || reader.ReadInt32() != FileVersion)
                        return null;
                    var count = reader.ReadInt32();
                    var lines = new List<TransitLineRecord>(count);
                    for (var i = 0; i < count; i++)
                    {
                        var line = new TransitLineRecord
                        {
                            Mode = (OsmTransitMode)reader.ReadByte(),
                            Ref = reader.ReadString(),
                            Name = reader.ReadString(),
                            Color = new Color32(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), reader.ReadByte()),
                        };
                        var stops = reader.ReadInt32();
                        for (var j = 0; j < stops; j++)
                            line.Stops.Add(new float3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()));
                        lines.Add(line);
                    }
                    return lines;
                }
            }
            catch (Exception ex)
            {
                Mod.log.Warn($"Transit line file {Path.GetFileName(path)} could not be read: {ex.Message}");
                return null;
            }
        }

        private static readonly Dictionary<string, Color32> NamedColours = new Dictionary<string, Color32>(StringComparer.OrdinalIgnoreCase)
        {
            ["red"] = new Color32(220, 40, 40, 255),
            ["green"] = new Color32(40, 160, 70, 255),
            ["blue"] = new Color32(40, 90, 210, 255),
            ["yellow"] = new Color32(240, 200, 30, 255),
            ["orange"] = new Color32(240, 130, 30, 255),
            ["purple"] = new Color32(130, 60, 170, 255),
            ["brown"] = new Color32(140, 90, 50, 255),
            ["pink"] = new Color32(230, 110, 170, 255),
            ["black"] = new Color32(40, 40, 40, 255),
            ["white"] = new Color32(235, 235, 235, 255),
            ["grey"] = new Color32(128, 128, 128, 255),
            ["gray"] = new Color32(128, 128, 128, 255),
            ["cyan"] = new Color32(30, 190, 210, 255),
            ["magenta"] = new Color32(200, 50, 180, 255),
            ["lime"] = new Color32(120, 210, 40, 255),
            ["navy"] = new Color32(20, 40, 120, 255),
            ["maroon"] = new Color32(128, 20, 30, 255),
            ["teal"] = new Color32(20, 128, 128, 255),
            ["olive"] = new Color32(128, 128, 20, 255),
            ["gold"] = new Color32(220, 180, 40, 255),
        };

        // Lines OSM gives no colour get one of these, picked by their ref, so each keeps its colour between imports.
        private static readonly Color32[] Palette =
        {
            new Color32(230, 80, 60, 255), new Color32(50, 120, 220, 255), new Color32(60, 170, 90, 255),
            new Color32(240, 170, 40, 255), new Color32(150, 80, 190, 255), new Color32(30, 170, 180, 255),
            new Color32(220, 90, 160, 255), new Color32(120, 150, 40, 255), new Color32(200, 120, 60, 255),
            new Color32(90, 100, 200, 255),
        };

        /// <summary>The OSM colour tag (#RGB, #RRGGBB or a common name), or a palette colour picked by the line's ref.</summary>
        public static Color32 ParseColour(string colour, string key)
        {
            var c = (colour ?? string.Empty).Trim();
            if (c.StartsWith("#", StringComparison.Ordinal))
            {
                var hex = c.Substring(1);
                if (hex.Length == 3)
                    hex = string.Concat(hex.Select(ch => new string(ch, 2)));
                if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
                    return new Color32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
            }
            if (NamedColours.TryGetValue(c, out var named))
                return named;
            var hash = 17;
            foreach (var ch in key ?? string.Empty)
                hash = hash * 31 + ch;
            return Palette[(hash & 0x7FFFFFFF) % Palette.Length];
        }
    }
}
