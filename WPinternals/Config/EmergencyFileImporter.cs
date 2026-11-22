using System;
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

    // Registers emergency files from a local copy of the layout that the Lumia care tools use:
    // one folder per product type, each with an emergency_flash_config.xml that names the files.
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
                try
                {
                    ImportSet(ConfigPath, Result);
                }
                catch (Exception Ex)
                {
                    Result.Failed++;
                    LogFile.Log("Emergency files not imported from: " + ConfigPath, LogType.FileAndConsole);
                    LogFile.LogException(Ex, LogType.FileOnly);
                }
            }

            return Result;
        }

        private static void ImportSet(string ConfigPath, EmergencyImportResult Result)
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

            string ProgrammerPath = Path.Combine(Folder, ProgrammerName);
            if (!File.Exists(ProgrammerPath))
            {
                throw new WPinternalsException("Programmer not found", "The file \"" + ProgrammerPath + "\" is missing.");
            }

            string PayloadPath = PayloadName == null ? null : Path.Combine(Folder, PayloadName);
            if (PayloadPath != null && !File.Exists(PayloadPath))
            {
                throw new WPinternalsException("Payload not found", "The file \"" + PayloadPath + "\" is missing.");
            }

            string Type = GetProductType(Path.GetFileName(Folder)) ?? GetProductType(PayloadName)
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
                return "No emergency files were found. Choose a folder that contains " + ConfigFileName + " files.";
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
