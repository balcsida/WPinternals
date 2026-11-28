using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WPinternals.HelperClasses;

namespace WPinternals.Models.Lumia.LumiaDB
{
    // Looks on LumiaDB for an FFU-image that can be the donor for the unlock patches. Those need files from a supported OS version.
    internal static class DonorFfuFinder
    {
        private const int MaxAttempts = 5;

        // The maintainer of LumiaDB keeps this image on the mirror, as the donor to take
        internal const string MirrorDonorFileName = "RM1085_1078.0053.10586.13169.12742.034EE8_retail_prod_signed.ffu";

        // The catalog names the OS build family of an image, but not the version of the files that the patches look at.
        // So the images are tried one by one, the most likely first. Only the needed part of an image is fetched.
        internal static List<(LumiaDbDevice Device, LumiaDbFirmware Firmware)> GetCandidates(List<LumiaDbDevice> Catalog)
        {
            return Catalog
                .SelectMany(d => LumiaDbModel.FindFirmwares(d, null).Select(f => (Device: d, Firmware: f, Rank: GetRank(d, f))))
                .Where(c => c.Rank < int.MaxValue)
                .GroupBy(c => (c.Device.HardwareModel, c.Rank / 10)) // The variants of a phone type share their OS files, so one of each is enough
                .Select(g => g.OrderBy(c => c.Rank).First())
                .OrderBy(c => c.Rank)
                .ThenBy(c => c.Device.HardwareModel, StringComparer.OrdinalIgnoreCase)
                .Select(c => (c.Device, c.Firmware))
                .ToList();
        }

        private static int GetRank(LumiaDbDevice Device, LumiaDbFirmware Firmware)
        {
            if (string.Equals(Firmware.FfuFileName, MirrorDonorFileName, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            // An RM-1104 image of build 10586.13169 was checked: its OS files are version 10.0.10586.318, which all the patches take.
            if (Firmware.FfuFileName.Contains(".10586.13169.", StringComparison.Ordinal))
            {
                return string.Equals(Device.HardwareModel, "RM-1104", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
            }

            if (Firmware.OS == null)
            {
                return int.MaxValue;
            }

            if (Firmware.OS.Contains("10.0.10586", StringComparison.Ordinal))
            {
                return 10;
            }

            if (Firmware.OS.Contains("10.0.15063", StringComparison.Ordinal) || Firmware.OS.Contains("10.0.15254", StringComparison.Ordinal) || Firmware.OS.Contains("10.0.10240", StringComparison.Ordinal))
            {
                return 20;
            }

            return int.MaxValue;
        }

        // The mirror first. It has only some of the images, and it can be down or moved, so the other host is the fallback.
        internal static string Download(LumiaDbDevice Device, LumiaDbFirmware Firmware, string Folder, Action<long, long> Progress)
        {
            try
            {
                return PartialFfuDownloader.Download(LumiaDbModel.GetMirrorFfuUrl(Firmware), Folder, Progress);
            }
            catch (Exception Ex)
            {
                LogFile.Log("The LumiaDB mirror did not give " + Firmware.FfuFileName + " (" + Ex.Message + "). Taking it from " + LumiaDbModel.DownloadUrl, LogType.FileOnly);
            }

            return PartialFfuDownloader.Download(LumiaDbModel.GetFfuUrl(Device, Firmware), Folder, Progress);
        }

        // Returns the path of a partial FFU that can be the donor, or null when none was found.
        // Blocks until done, so call this on a worker thread.
        internal static string Find(Func<string, bool> IsSupportedOsVersion, string DownloadFolder, Action<string> Report)
        {
            Report("Looking on LumiaDB for an FFU-image with a supported OS-version...");

            foreach ((LumiaDbDevice Device, LumiaDbFirmware Firmware) in GetCandidates(LumiaDbModel.GetCatalog()).Take(MaxAttempts))
            {
                Report("Downloading the needed part of " + Firmware.FfuFileName + "...");

                string PartialPath = Download(Device, Firmware, Path.Combine(DownloadFolder, Device.HardwareModel),
                    (Done, Total) => Report("Downloading the needed part of " + Firmware.FfuFileName + ": " + (Done / 1024 / 1024) + " of " + (Total / 1024 / 1024) + " MB"));

                string OsVersion = new FFU(PartialPath).GetOSVersion();
                LogFile.Log("Donor candidate " + Firmware.FfuFileName + " has OS version " + OsVersion, LogType.FileOnly);

                if (IsSupportedOsVersion(OsVersion))
                {
                    return PartialPath;
                }

                File.Delete(PartialPath);
            }

            return null;
        }
    }
}
