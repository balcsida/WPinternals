using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WPinternals.Models.Lumia.LumiaDB
{
    internal class LumiaDbFirmware
    {
        internal string PackageTitle;       // RM-1085 VAR EURO 3B CV BLACK
        internal string Firmware;           // 1078.0053.10586.13169.12742
        internal string OS;                 // Windows 10 Mobile November Update (Threshold 2) - 10.0.10586 (Version 1511)
        internal string ProductCode;        // 059X4T0
        internal string FfuFileName;
        internal string EmergencyFileName;  // RM-1085.zip
        internal string Sbl3FileName;       // Engineering SBL3, only listed for the older Spec A phones
        internal string Notification;       // Set when LumiaDB lists the package but cannot serve it
    }

    internal class LumiaDbDevice
    {
        internal string HardwareModel;      // RM-1085
        internal string PhoneModel;         // Lumia 950 XL
        internal string Variant;
        internal List<LumiaDbFirmware> Firmwares = [];
    }

    // LumiaDB (https://lumiadb.com) keeps the Lumia firmware that Microsoft no longer hosts.
    // The catalog is a single JSON file. The files are served by path from a separate download host.
    internal static class LumiaDbModel
    {
        internal const string CatalogUrl = "https://lumiadb.com/database.json";
        internal const string DownloadUrl = "https://api.lumiadb.com/";

        // A faster host with a few of the images. The maintainer of LumiaDB asked to take the donor image for the unlock from
        // here, and to keep the other host as the fallback for when this one is gone or moved.
        internal const string MirrorUrl = "https://mirror2.lumiadb.com/lumiadbmirror/";

        // The maintainer of LumiaDB asked for a User-Agent of this form, to tell the requests of this app from those of browsers
        internal const string ProjectUrl = "https://github.com/balcsida/WPinternals";
        internal static readonly string UserAgent = "WPInternals/" + (System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0") + " (+" + ProjectUrl + ")";

        internal static void SetUserAgent(HttpClient Client)
        {
            Client.DefaultRequestHeaders.UserAgent.Clear();
            Client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        }

        private static readonly object CatalogLock = new();
        private static List<LumiaDbDevice> Catalog;

        // Downloaded once per run. The file is about 2 MB.
        internal static List<LumiaDbDevice> GetCatalog()
        {
            lock (CatalogLock)
            {
                if (Catalog == null)
                {
                    using HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(60) };
                    SetUserAgent(Client);
                    Catalog = ParseCatalog(Client.GetStringAsync(CatalogUrl).GetAwaiter().GetResult());
                }

                return Catalog;
            }
        }

        internal static List<LumiaDbDevice> ParseCatalog(string Json)
        {
            List<LumiaDbDevice> Devices = [];

            using JsonDocument Document = JsonDocument.Parse(Json);
            foreach (JsonElement DeviceElement in Document.RootElement.EnumerateArray())
            {
                LumiaDbDevice Device = new()
                {
                    HardwareModel = GetString(DeviceElement, "hardwareModel"),
                    PhoneModel = GetString(DeviceElement, "phoneModel"),
                    Variant = GetString(DeviceElement, "variant")
                };

                if (Device.HardwareModel == null)
                {
                    continue;
                }

                if (DeviceElement.TryGetProperty("firmwares", out JsonElement FirmwaresElement) && FirmwaresElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement FirmwareElement in FirmwaresElement.EnumerateArray())
                    {
                        Device.Firmwares.Add(new LumiaDbFirmware
                        {
                            PackageTitle = GetString(FirmwareElement, "packageTitle"),
                            Firmware = GetString(FirmwareElement, "firmware"),
                            OS = GetString(FirmwareElement, "os"),
                            ProductCode = GetString(FirmwareElement, "productCode"),
                            FfuFileName = GetString(FirmwareElement, "ffuFilename"),
                            EmergencyFileName = GetString(FirmwareElement, "emergencyFilename"),
                            Sbl3FileName = GetString(FirmwareElement, "sbl3"),
                            Notification = GetString(FirmwareElement, "notification")
                        });
                    }
                }

                Devices.Add(Device);
            }

            return Devices;
        }

        private static string GetString(JsonElement Element, string Name)
        {
            return Element.ValueKind == JsonValueKind.Object && Element.TryGetProperty(Name, out JsonElement Value) && Value.ValueKind == JsonValueKind.String && Value.GetString().Length > 0
                ? Value.GetString()
                : null;
        }

        // "rm1085" and "RM-1085" both give "RM-1085". Anything else is only trimmed and upper-cased.
        internal static string NormalizeProductType(string ProductType)
        {
            if (string.IsNullOrWhiteSpace(ProductType))
            {
                return null;
            }

            string Result = ProductType.Trim().ToUpperInvariant();
            Match Match = Regex.Match(Result, @"^RM-?(\d+)$");
            return Match.Success ? "RM-" + Match.Groups[1].Value : Result;
        }

        internal static LumiaDbDevice FindDevice(List<LumiaDbDevice> Devices, string ProductType)
        {
            string Wanted = NormalizeProductType(ProductType);
            return Wanted == null ? null : Devices.Find(d => string.Equals(d.HardwareModel, Wanted, StringComparison.OrdinalIgnoreCase));
        }

        // The packages that can be downloaded for this phone, newest firmware first, one entry per FFU file.
        // Without a product code this is every FFU known for the product type.
        internal static List<LumiaDbFirmware> FindFirmwares(LumiaDbDevice Device, string ProductCode)
        {
            string Code = string.IsNullOrWhiteSpace(ProductCode) ? null : ProductCode.Trim();

            return Device.Firmwares
                .Where(f => f.FfuFileName != null && f.Notification == null)
                .Where(f => Code == null || string.Equals(f.ProductCode, Code, StringComparison.OrdinalIgnoreCase))
                .GroupBy(f => f.FfuFileName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderByDescending(f => f.Firmware, FirmwareComparer.Instance)
                .ToList();
        }

        // For a product code that LumiaDB has no FFU for: the FFUs of the other variants of the same phone type.
        // The maintainer of LumiaDB asked for this instead of an error, with the global or a country variant first.
        internal static List<LumiaDbFirmware> FindFallbackFirmwares(LumiaDbDevice Device)
        {
            return Device.Firmwares
                .Where(f => f.FfuFileName != null && f.Notification == null)
                .GroupBy(f => f.FfuFileName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(GetVariantRank).First())
                .OrderBy(GetVariantRank)
                .ThenByDescending(f => f.Firmware, FirmwareComparer.Instance)
                .ToList();
        }

        // Package titles read like "RM-1077 GLOBAL SWAP", "RM-1085 VAR EURO 3B CV BLACK" (CV is a country variant)
        // or "RM-1085 VAR EURO DE VODAFONE SL BLACK" (an operator variant).
        private static int GetVariantRank(LumiaDbFirmware Firmware)
        {
            string Title = Firmware.PackageTitle ?? "";
            return Regex.IsMatch(Title, @"\bGLOBAL\b", RegexOptions.IgnoreCase) ? 0
                : Regex.IsMatch(Title, @"\bCV\b", RegexOptions.IgnoreCase) ? 1
                : 2;
        }

        internal static string GetFfuUrl(LumiaDbDevice Device, LumiaDbFirmware Firmware)
        {
            return DownloadUrl + Uri.EscapeDataString(Device.HardwareModel) + "/" + Uri.EscapeDataString(Firmware.FfuFileName);
        }

        internal static string GetMirrorFfuUrl(LumiaDbFirmware Firmware)
        {
            return MirrorUrl + Uri.EscapeDataString(Firmware.FfuFileName);
        }

        // Emergency files come as one zip per product type.
        internal static string GetEmergencyUrl(LumiaDbDevice Device)
        {
            string FileName = Device.Firmwares.Select(f => f.EmergencyFileName).FirstOrDefault(n => n != null);
            return FileName == null ? null : DownloadUrl + Uri.EscapeDataString(Device.HardwareModel) + "/" + Uri.EscapeDataString(FileName);
        }

        internal static string GetSbl3Url(LumiaDbDevice Device)
        {
            string FileName = Device.Firmwares.Select(f => f.Sbl3FileName).FirstOrDefault(n => n != null);
            return FileName == null ? null : DownloadUrl + "SBL3/" + Uri.EscapeDataString(FileName);
        }

        // Firmware versions are dotted numbers of differing length, so compare them part by part.
        private sealed class FirmwareComparer : IComparer<string>
        {
            internal static readonly FirmwareComparer Instance = new();

            public int Compare(string X, string Y)
            {
                string[] PartsX = (X ?? "").Split('.');
                string[] PartsY = (Y ?? "").Split('.');

                for (int i = 0; i < Math.Max(PartsX.Length, PartsY.Length); i++)
                {
                    string PartX = i < PartsX.Length ? PartsX[i] : "";
                    string PartY = i < PartsY.Length ? PartsY[i] : "";

                    int Result = long.TryParse(PartX, out long NumberX) && long.TryParse(PartY, out long NumberY)
                        ? NumberX.CompareTo(NumberY)
                        : string.CompareOrdinal(PartX, PartY);

                    if (Result != 0)
                    {
                        return Result;
                    }
                }

                return 0;
            }
        }
    }
}
