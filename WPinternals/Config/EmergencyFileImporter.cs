﻿using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using WPinternals.HelperClasses;

namespace WPinternals.Config
{
    internal class EmergencyImportResult
    {
        internal List<string> AddedTypes = [];
        internal int AlreadyPresent;
        internal int Failed;

        // Spec A sets (hex loader + mbn image). These are not kept in the emergency repository.
        // The unlock screen takes them through its "loaders" folder instead.
        internal List<string> LegacyFolders = [];

        internal int Total => AddedTypes.Count + AlreadyPresent + Failed + LegacyFolders.Count;
    }

    // Registers emergency files from a local folder. Two layouts are understood:
    // - the one the Lumia care tools use: a folder per product type, with an emergency_flash_config.xml that names the files
    // - a folder that simply holds one programmer (.ede) and its payload (.edp), which is what an unpacked LumiaDB package looks like
    internal static class EmergencyFileImporter
    {
        internal const string ConfigFileName = "emergency_flash_config.xml";

        internal static EmergencyImportResult ImportFolder(string RootPath)
        {
            if (!Directory.Exists(RootPath))
            {
                throw new WPinternalsException("Folder not found", "The folder \"" + RootPath + "\" does not exist.");
            }

            EmergencyImportResult Result = new();
            EnumerationOptions Options = new() { RecurseSubdirectories = true, IgnoreInaccessible = true };

            foreach (string ConfigPath in Directory.EnumerateFiles(RootPath, ConfigFileName, Options).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                Try(() => ImportConfiguredSet(ConfigPath, Result), ConfigPath, Result);
            }

            foreach (string Folder in FoldersWith(RootPath, "*.ede", Options).Where(f => !File.Exists(Path.Combine(f, ConfigFileName))))
            {
                Try(() => ImportLooseSet(Folder, Result), Folder, Result);
            }

            foreach (string Folder in FoldersWith(RootPath, "*.hex", Options))
            {
                bool IsLooseLegacySet = !File.Exists(Path.Combine(Folder, ConfigFileName))
                    && Directory.GetFiles(Folder, "*.ede").Length == 0
                    && Directory.GetFiles(Folder, "*.mbn").Length > 0;

                if (IsLooseLegacySet)
                {
                    Result.LegacyFolders.Add(Folder);
                }
            }

            return Result;
        }

        private static IEnumerable<string> FoldersWith(string RootPath, string Pattern, EnumerationOptions Options)
        {
            return Directory.EnumerateFiles(RootPath, Pattern, Options)
                .Select(Path.GetDirectoryName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static void Try(Action Import, string Source, EmergencyImportResult Result)
        {
            try
            {
                Import();
            }
            catch (Exception Ex)
            {
                Result.Failed++;
                LogFile.Log("Emergency files not imported from: " + Source, LogType.FileAndConsole);
                LogFile.LogException(Ex, LogType.FileOnly);
            }
        }

        private static void ImportConfiguredSet(string ConfigPath, EmergencyImportResult Result)
        {
            string Folder = Path.GetDirectoryName(ConfigPath);
            XElement Root = XDocument.Load(ConfigPath).Root;

            string ProgrammerName = (string)Root.Descendants("first_boot_image").FirstOrDefault(e => (string)e.Attribute("programmer") == "true")?.Attribute("image_path")
                ?? (string)Root.Descendants("first_boot_image").FirstOrDefault()?.Attribute("image_path");
            string PayloadName = (string)Root.Descendants("firehose_image").FirstOrDefault()?.Attribute("image_path");

            if (ProgrammerName == null)
            {
                if (Root.Descendants("hex_flasher").Any())
                {
                    Result.LegacyFolders.Add(Folder);
                    return;
                }

                throw new WPinternalsException("Unknown emergency config", "No programmer is listed in \"" + ConfigPath + "\".");
            }

            Register(Folder, Path.Combine(Folder, ProgrammerName), PayloadName == null ? null : Path.Combine(Folder, PayloadName), Result);
        }

        private static void ImportLooseSet(string Folder, EmergencyImportResult Result)
        {
            string[] Programmers = Directory.GetFiles(Folder, "*.ede");
            string[] Payloads = Directory.GetFiles(Folder, "*.edp");

            if (Programmers.Length != 1 || Payloads.Length > 1)
            {
                throw new WPinternalsException("Ambiguous emergency files", "The folder \"" + Folder + "\" holds more than one programmer or payload and has no " + ConfigFileName + " to tell them apart.");
            }

            Register(Folder, Programmers[0], Payloads.Length == 1 ? Payloads[0] : null, Result);
        }

        private static void Register(string Folder, string ProgrammerPath, string PayloadPath, EmergencyImportResult Result)
        {
            if (!File.Exists(ProgrammerPath))
            {
                throw new WPinternalsException("Programmer not found", "The file \"" + ProgrammerPath + "\" is missing.");
            }

            if (PayloadPath != null && !File.Exists(PayloadPath))
            {
                throw new WPinternalsException("Payload not found", "The file \"" + PayloadPath + "\" is missing.");
            }

            string Type = GetProductType(Path.GetFileName(Folder)) ?? GetProductType(Path.GetFileName(PayloadPath))
                ?? throw new WPinternalsException("Unknown product type", "The product type could not be derived from \"" + Folder + "\".");

            bool Known = App.Config.EmergencyRepository.Any(e =>
                e.Type == Type
                && string.Equals(e.ProgrammerPath, ProgrammerPath, StringComparison.CurrentCultureIgnoreCase)
                && string.Equals(e.PayloadPath, PayloadPath, StringComparison.CurrentCultureIgnoreCase));

            if (Known)
            {
                Result.AlreadyPresent++;
                return;
            }

            // The repository is searched by root key hash, so a file without a certificate chain is of no use in it.
            if (new QualcommPartition(ProgrammerPath).RootKeyHash == null)
            {
                throw new WPinternalsException("Invalid programmer", "The file \"" + ProgrammerPath + "\" is not a signed programmer.");
            }

            App.Config.AddEmergencyToRepository(Type, ProgrammerPath, PayloadPath);
            Result.AddedTypes.Add(Type);
        }

        // "RM-1085" and "RM1085_fh.edp" both give "RM-1085", which is how the phone reports its type.
        internal static string GetProductType(string Name)
        {
            if (Name == null)
            {
                return null;
            }

            Match Match = Regex.Match(Name, @"^RM-?(\d{3,4})(?!\d)", RegexOptions.IgnoreCase);
            return Match.Success ? "RM-" + Match.Groups[1].Value : null;
        }

        internal static string Describe(EmergencyImportResult Result)
        {
            if (Result.Total == 0)
            {
                return "No emergency files were found in that folder.";
            }

            List<string> Parts = [];
            if (Result.AddedTypes.Count > 0)
            {
                Parts.Add("Added emergency files for " + Result.AddedTypes.Count + " product type" + (Result.AddedTypes.Count == 1 ? "" : "s") + ".");
            }

            if (Result.AlreadyPresent > 0)
            {
                Parts.Add(Result.AlreadyPresent + " already in the repository.");
            }

            if (Result.LegacyFolders.Count > 0)
            {
                Parts.Add(Result.LegacyFolders.Count + " older loader set" + (Result.LegacyFolders.Count == 1 ? "" : "s") + " (hex and mbn) skipped: select that folder as the loaders path when unlocking.");
            }

            if (Result.Failed > 0)
            {
                Parts.Add(Result.Failed + " could not be imported, see the log.");
            }

            return string.Join(" ", Parts);
        }
    }
}
