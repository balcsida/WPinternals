using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Serialization;
using WPinternals.HelperClasses;

namespace WPinternals.Config
{
    // The file format of exported flashing profiles, and of the list that comes with the app
    [XmlRoot("FlashProfiles")]
    public class FlashProfileList
    {
        [XmlElement("FlashProfile")]
        public List<FlashProfile> Profiles = [];
    }

    internal class FlashProfileImportResult
    {
        internal int Added;
        internal int AlreadyKnown;
        internal int NotValid;
    }

    // A flashing profile holds the settings with which the custom flash gets through on a phone. They follow from the firmware of
    // the phone and from the FFU that is used as the template, so a profile that was found on one phone should fit every phone with
    // the same firmware. Without a profile the settings are searched for, with a restart of the phone for every try.
    // Profiles that are found are saved in the config of this PC. This class adds a list that comes with the app, and a way to
    // carry saved profiles to another PC.
    // More than one setting can be accepted by the same phone. The scan saves the first one the phone accepts, and that is not
    // always one that carries a long flash. See the note in Assets\FlashProfiles.xml.
    internal static class FlashProfileStore
    {
        private const string BuiltInResource = "WPinternals.Assets.FlashProfiles.xml";

        // The scan only tries sizes that are a small multiple of the memory gap it estimates, which is under a megabyte on the phones
        // that were seen. A profile from a file is sent to the phone as it is, so anything far outside of that is not taken.
        private const uint MaximumFillSize = 0x4000000;
        private const uint MaximumHeaderSurplus = 0x100000;

        private static List<FlashProfile> _BuiltIn;
        internal static List<FlashProfile> BuiltIn
        {
            get
            {
                if (_BuiltIn == null)
                {
                    List<FlashProfile> Result = [];
                    try
                    {
                        using Stream Resource = typeof(FlashProfileStore).Assembly.GetManifestResourceStream(BuiltInResource);
                        Result = Read(Resource).Where(IsValid).ToList();
                        Result.ForEach(p => p.IsBuiltIn = true);
                    }
                    catch (Exception Ex)
                    {
                        LogFile.LogException(Ex, LogType.FileOnly);
                    }

                    _BuiltIn = Result;
                }

                return _BuiltIn;
            }
        }

        internal static bool Matches(FlashProfile Profile, string PlatformID, string PhoneFirmware, string FfuFirmware)
        {
            return string.Equals(Profile.PlatformID, PlatformID, StringComparison.CurrentCultureIgnoreCase) &&
                string.Equals(Profile.PhoneFirmware, PhoneFirmware, StringComparison.CurrentCultureIgnoreCase) &&
                ((FfuFirmware == null) || string.Equals(Profile.FfuFirmware, FfuFirmware, StringComparison.CurrentCultureIgnoreCase));
        }

        internal static FlashProfile FindBuiltIn(string PlatformID, string PhoneFirmware, string FfuFirmware)
        {
            return BuiltIn.Find(p => Matches(p, PlatformID, PhoneFirmware, FfuFirmware));
        }

        internal static bool IsValid(FlashProfile Profile)
        {
            return !string.IsNullOrWhiteSpace(Profile.PlatformID) &&
                !string.IsNullOrWhiteSpace(Profile.PhoneFirmware) &&
                !string.IsNullOrWhiteSpace(Profile.FfuFirmware) &&
                (Profile.FillSize <= MaximumFillSize) &&
                (Profile.HeaderSize > Profile.FillSize) &&
                ((Profile.HeaderSize - Profile.FillSize) <= MaximumHeaderSurplus);
        }

        private static List<FlashProfile> Read(Stream Source)
        {
            XmlSerializer Serializer = new(typeof(FlashProfileList), "");
            return ((FlashProfileList)Serializer.Deserialize(Source)).Profiles ?? [];
        }

        // Writes the profiles that are saved on this PC. Returns how many.
        // The product code is left out. It is not needed to find the profile again, and it says where a phone was sold.
        internal static int Export(string FilePath)
        {
            FlashProfileList List = new()
            {
                Profiles = App.Config.FlashProfiles.Where(IsValid).Select(p => new FlashProfile
                {
                    Type = p.Type,
                    PlatformID = p.PlatformID,
                    PhoneFirmware = p.PhoneFirmware,
                    FfuFirmware = p.FfuFirmware,
                    FillSize = p.FillSize,
                    HeaderSize = p.HeaderSize,
                    AssumeImageHeaderFallsInGap = p.AssumeImageHeaderFallsInGap,
                    AllocateAsyncBuffersOnPhone = p.AllocateAsyncBuffersOnPhone
                }).ToList()
            };

            XmlSerializer Serializer = new(typeof(FlashProfileList), "");
            XmlSerializerNamespaces Namespaces = new();
            Namespaces.Add("", "");
            using (StreamWriter Writer = new(FilePath))
            {
                Serializer.Serialize(Writer, List, Namespaces);
            }

            LogFile.Log("Exported " + Count(List.Profiles.Count) + " to: " + FilePath, LogType.FileAndConsole);
            return List.Profiles.Count;
        }

        // Adds the profiles of a file to the ones that are saved on this PC. A profile that is saved here already stays as it is,
        // because that one was found on a phone that was connected to this PC.
        internal static FlashProfileImportResult Import(string FilePath)
        {
            List<FlashProfile> Profiles;
            try
            {
                using FileStream Source = new(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                Profiles = Read(Source);
            }
            catch (Exception Ex)
            {
                LogFile.LogException(Ex, LogType.FileOnly);
                throw new WPinternalsException("This is not a file with flashing profiles", "The file could not be read: " + FilePath, Ex);
            }

            FlashProfileImportResult Result = new();
            foreach (FlashProfile Profile in Profiles)
            {
                if (!IsValid(Profile))
                {
                    Result.NotValid++;
                }
                else if (App.Config.FindSavedProfile(Profile.PlatformID, Profile.PhoneFirmware, Profile.FfuFirmware) != null)
                {
                    Result.AlreadyKnown++;
                }
                else
                {
                    Profile.ProductCode = null;
                    App.Config.FlashProfiles.Add(Profile);
                    Result.Added++;
                }
            }

            if (Result.Added > 0)
            {
                App.Config.WriteConfig();
            }

            LogFile.Log("Flashing profiles from " + FilePath + ": " + Describe(Result), LogType.FileAndConsole);
            return Result;
        }

        internal static string Describe(FlashProfileImportResult Result)
        {
            if ((Result.Added + Result.AlreadyKnown + Result.NotValid) == 0)
            {
                return "There are no flashing profiles in that file.";
            }

            List<string> Parts = ["Imported " + Count(Result.Added) + "."];
            if (Result.AlreadyKnown > 0)
            {
                Parts.Add(Result.AlreadyKnown + " already saved on this PC.");
            }

            if (Result.NotValid > 0)
            {
                Parts.Add(Result.NotValid + " skipped, because the values are not valid.");
            }

            return string.Join(" ", Parts);
        }

        internal static string Count(int Number)
        {
            return Number + " flashing profile" + (Number == 1 ? "" : "s");
        }

        internal static string Summary()
        {
            return "A flashing profile is what the scan before the first flash of a phone finds. With the profile of someone who has the same phone and firmware, that scan is not needed. " + Totals();
        }

        internal static string Totals()
        {
            return "Saved on this PC: " + App.Config.FlashProfiles.Count + ". Built in: " + BuiltIn.Count + ".";
        }
    }
}
