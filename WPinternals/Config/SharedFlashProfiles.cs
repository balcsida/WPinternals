// Copyright (c) 2018, Rene Lergner - @Heathcliff74xda
//
// Permission is hereby granted, free of charge, to any person obtaining a
// copy of this software and associated documentation files (the "Software"),
// to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense,
// and/or sell copies of the Software, and to permit persons to whom the
// Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.

using Microsoft.Win32;
using System;
using System.Collections.Generic;

using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using WPinternals.HelperClasses;
using WPinternals.Models.Lumia.LumiaDB;

namespace WPinternals.Config
{
    // Flashing profiles shared between installs, through the service in the FlashProfileService folder of the repository.
    //
    // Before a custom flash, when there is no profile on this PC and none comes with the app, the app asks the service
    // for one that worked on the same phone firmware with the same FFU firmware. After a custom flash, and only when the
    // user agreed to it, the app sends what happened: the settings, whether the flash got through and how many chunks.
    // A shared profile that does not work costs one failed try, after that the app scans as usual.
    internal static class SharedFlashProfiles
    {
        internal const string ServiceUrl = "https://wpinternals-flash-profiles.balcsida.workers.dev";

        private const string RegistryKey = @"HKEY_CURRENT_USER\Software\WPInternals";
        private const string ShareValueName = "ShareFlashResults";
        private const string InstallIdValueName = "FlashResultsInstallId";

        private static readonly HttpClient Client = CreateClient();

        private static HttpClient CreateClient()
        {
            HttpClient NewClient = new()
            {
                BaseAddress = new Uri(ServiceUrl),
                Timeout = TimeSpan.FromSeconds(10)
            };
            LumiaDbModel.SetUserAgent(NewClient);
            return NewClient;
        }

        // null when the user was not asked yet
        internal static bool? ShareResults
        {
            get
            {
                return Registry.GetValue(RegistryKey, ShareValueName, null) is int Choice ? Choice != 0 : null;
            }
            set
            {
                if (value == null)
                {
                    Registry.CurrentUser.OpenSubKey(@"Software\WPInternals", true)?.DeleteValue(ShareValueName, false);
                }
                else
                {
                    Registry.SetValue(RegistryKey, ShareValueName, value.Value ? 1 : 0, RegistryValueKind.DWord);
                }
            }
        }

        // A random number that tells reports of this install from those of others. It says nothing about the PC or the phone.
        private static string InstallId
        {
            get
            {
                if (Registry.GetValue(RegistryKey, InstallIdValueName, null) is string Id && Guid.TryParse(Id, out _))
                {
                    return Id;
                }

                string NewId = Guid.NewGuid().ToString();
                Registry.SetValue(RegistryKey, InstallIdValueName, NewId, RegistryValueKind.String);
                return NewId;
            }
        }

        internal const string ShareQuestion =
            "Do you want to share how custom flashes go on your phone with other users of Windows Phone Internals?\n\n" +
            "Finding the flashing profile of a phone takes many tries, and every try restarts the phone. " +
            "When people share the profiles that worked, the next person with the same phone firmware can skip that search.\n\n" +
            "After each custom flash this is sent to " + ServiceUrl + ":\n" +
            "- the phone type (like RM-1045), the platform ID and the firmware versions of the phone and the FFU-file\n" +
            "- the flashing settings that were used, whether the flash got through and how many chunks it wrote\n" +
            "- the version of this app and a random number that tells this PC's reports from others\n\n" +
            "No serial number, IMEI, product code, file or anything from the phone's storage is sent. " +
            "You can change this later on the Download page.";

        // Asks once, the first time there is something to share. Not on the command line, there nothing is shared unless
        // it was switched on in the app before.
        internal static void AskOnce()
        {
            if ((ShareResults != null) || (Environment.GetCommandLineArgs().Length > 1) || (Application.Current == null))
            {
                return;
            }

            Application.Current.Dispatcher.Invoke(() =>
            {
                MessageBoxResult Answer = MessageBox.Show(ShareQuestion, "Share flashing results", MessageBoxButton.YesNo, MessageBoxImage.Question);
                ShareResults = Answer == MessageBoxResult.Yes;
            });
        }

        private class SharedProfileList
        {
            public List<SharedProfile> profiles { get; set; }
        }

        private class SharedProfile
        {
            public string profile { get; set; }
            public int installs { get; set; }
            public int networks { get; set; }
            public int failures { get; set; }
            public long maxChunks { get; set; }
            public bool confirmed { get; set; }
        }

        // Returns the best shared profile for this phone and FFU firmware, or null. Never throws: without the service the
        // app scans as it always did.
        internal static async Task<FlashProfile> Find(string Type, string PlatformID, string PhoneFirmware, string FfuFirmware)
        {
            if (string.IsNullOrEmpty(PlatformID) || string.IsNullOrEmpty(PhoneFirmware) || string.IsNullOrEmpty(FfuFirmware))
            {
                return null;
            }

            try
            {
                string Query = "/v1/profiles?platform=" + Uri.EscapeDataString(PlatformID) +
                    "&phoneFirmware=" + Uri.EscapeDataString(PhoneFirmware) +
                    "&ffuFirmware=" + Uri.EscapeDataString(FfuFirmware);
                SharedProfileList Result = await Client.GetFromJsonAsync<SharedProfileList>(Query);

                foreach (SharedProfile Shared in Result?.profiles ?? [])
                {
                    FlashProfile Profile = new()
                    {
                        Type = Type,
                        PlatformID = PlatformID,
                        PhoneFirmware = PhoneFirmware,
                        FfuFirmware = FfuFirmware,
                        IsShared = true,
                        IsConfirmed = Shared.confirmed,
                        SharedInstalls = Shared.installs
                    };

                    try
                    {
                        Profile.ProfileAsString = Shared.profile;
                    }
                    catch (FormatException)
                    {
                        continue;
                    }

                    // The same checks as for a profile that is imported from a file
                    if (FlashProfileStore.IsValid(Profile))
                    {
                        return Profile;
                    }
                }
            }
            catch (Exception Ex)
            {
                LogFile.Log("Shared flashing profiles could not be looked up: " + Ex.Message, LogType.FileOnly);
            }

            return null;
        }

        // Sends what happened with a custom flash, in the background, when the user agreed to it. Never throws.
        internal static void Report(string Type, string PlatformID, string PhoneFirmware, string FfuFirmware, uint FillSize, uint HeaderSize, bool AssumeImageHeaderFallsInGap, bool AllocateAsyncBuffersOnPhone, string Origin, bool Succeeded, long ChunksDone, long ChunksTotal)
        {
            if (ShareResults != true)
            {
                return;
            }

            try
            {
                FlashProfile Settings = new()
                {
                    FillSize = FillSize,
                    HeaderSize = HeaderSize,
                    AssumeImageHeaderFallsInGap = AssumeImageHeaderFallsInGap,
                    AllocateAsyncBuffersOnPhone = AllocateAsyncBuffersOnPhone
                };

                Version AppVersion = Assembly.GetExecutingAssembly().GetName().Version;
                var Body = new
                {
                    installId = InstallId,
                    appVersion = AppVersion?.ToString() ?? "0",
                    type = Type ?? "",
                    platformId = PlatformID,
                    phoneFirmware = PhoneFirmware,
                    ffuFirmware = FfuFirmware,
                    profile = Settings.ProfileAsString,
                    origin = Origin,
                    outcome = Succeeded ? "success" : "failed",
                    chunksDone = ChunksDone,
                    chunksTotal = Math.Max(ChunksTotal, ChunksDone)
                };

                _ = Task.Run(async () =>
                {
                    try
                    {
                        using HttpResponseMessage Response = await Client.PostAsJsonAsync("/v1/reports", Body);
                        if (!Response.IsSuccessStatusCode)
                        {
                            LogFile.Log("Flashing result was not shared: " + (int)Response.StatusCode + " " + await Response.Content.ReadAsStringAsync(), LogType.FileOnly);
                        }
                    }
                    catch (Exception Ex)
                    {
                        LogFile.Log("Flashing result was not shared: " + Ex.Message, LogType.FileOnly);
                    }
                });
            }
            catch (Exception Ex)
            {
                LogFile.Log("Flashing result was not shared: " + Ex.Message, LogType.FileOnly);
            }
        }

        internal static string OriginOf(FlashProfile Profile)
        {
            return Profile == null ? "scan" : Profile.IsShared ? "shared" : Profile.IsBuiltIn ? "builtin" : "saved";
        }
    }
}
