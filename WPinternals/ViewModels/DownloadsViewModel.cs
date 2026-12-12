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
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Data;
using System.Windows.Threading;
using WPinternals.Config;
using WPinternals.HelperClasses;
using WPinternals.Models.Lumia.LumiaDB;
using WPinternals.Models.Lumia.NCSd;
using WPinternals.Models.UEFIApps.Flash;
using WPinternals.Models.UEFIApps.PhoneInfo;

namespace WPinternals
{
    internal class DownloadsViewModel : ContextViewModel
    {
        private readonly PhoneNotifierViewModel Notifier;
        private readonly DispatcherTimer SpeedTimer;
        private bool IsSearching = false;

        internal DownloadsViewModel(PhoneNotifierViewModel Notifier)
        {
            IsSwitchingInterface = false;
            IsFlashModeOperation = false;
            this.Notifier = Notifier;
            Notifier.NewDeviceArrived += Notifier_NewDeviceArrived;

            RegistryKey Key = Registry.CurrentUser.OpenSubKey(@"Software\WPInternals", true) ?? Registry.CurrentUser.CreateSubKey(@"Software\WPInternals");

            DownloadFolder = (string)Key.GetValue("DownloadFolder", @"C:\ProgramData\WPinternals\Repository");
            _PartialFfuDownload = !(Key.GetValue("PartialFfuDownload") is int Choice && Choice == 0);
            Key.Close();

            // Without this timer the speed and the time left of a download stay at zero.
            // It ticks on the UI thread, which is also where the download list changes.
            SpeedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            SpeedTimer.Tick += (s, e) => UpdateDownloadSpeeds();
            SpeedTimer.Start();

            AddFFUCommand = new DelegateCommand(() =>
            {
                string FFUPath = null;

                OpenFileDialog dlg = new()
                {
                    DefaultExt = ".ffu", // Default file extension
                    Filter = "ROM images (.ffu)|*.ffu" // Filter files by extension 
                };

                bool? result = dlg.ShowDialog();

                if (result == true)
                {
                    FFUPath = dlg.FileName;
                    string FFUFile = Path.GetFileName(FFUPath);

                    try
                    {
                        App.Config.AddFfuToRepository(FFUPath);
                        App.Config.WriteConfig();
                        LastFFUStatusText = $"File \"{FFUFile}\" was added to the repository.";
                    }
                    catch (WPinternalsException Ex)
                    {
                        LastFFUStatusText = $"Error: {Ex.Message}. File \"{FFUFile}\" was not added.";
                    }
                    catch (Exception ex)
                    {
                        LogFile.Log("An unexpected error happened", LogType.FileAndConsole);
                        LogFile.Log(ex.GetType().ToString(), LogType.FileAndConsole);
                        LogFile.Log(ex.Message, LogType.FileAndConsole);
                        LogFile.Log(ex.StackTrace, LogType.FileAndConsole);

                        LastFFUStatusText = $"Error: File \"{FFUFile}\" was not added.";
                    }
                }
                else
                {
                    LastFFUStatusText = null;
                }
            });

            AddSecWIMCommand = new DelegateCommand(() =>
            {
                string SecWIMPath = null;

                OpenFileDialog dlg = new()
                {
                    DefaultExt = ".secwim", // Default file extension
                    Filter = "Secure WIM images (.secwim)|*.secwim" // Filter files by extension 
                };

                bool? result = dlg.ShowDialog();

                if (result == true)
                {
                    SecWIMPath = dlg.FileName;
                    string SecWIMFile = Path.GetFileName(SecWIMPath);

                    try
                    {
                        App.Config.AddSecWimToRepository(SecWIMPath, FirmwareVersion);
                        App.Config.WriteConfig();
                        LastSecWIMStatusText = $"File \"{SecWIMFile}\" was added to the repository.";
                    }
                    catch (WPinternalsException Ex)
                    {
                        LastSecWIMStatusText = $"Error: {Ex.Message}. File \"{SecWIMFile}\" was not added.";
                    }
                    catch (Exception ex)
                    {
                        LogFile.Log("An unexpected error happened", LogType.FileAndConsole);
                        LogFile.Log(ex.GetType().ToString(), LogType.FileAndConsole);
                        LogFile.Log(ex.Message, LogType.FileAndConsole);
                        LogFile.Log(ex.StackTrace, LogType.FileAndConsole);

                        LastSecWIMStatusText = $"Error: File \"{SecWIMFile}\" was not added.";
                    }
                }
                else
                {
                    LastSecWIMStatusText = null;
                }
            });

            ExportFlashProfilesCommand = new DelegateCommand(() =>
            {
                if (App.Config.FlashProfiles.Count == 0)
                {
                    FlashProfileStatusText = "There are no flashing profiles saved on this PC yet. One is saved when the scan before a flash finds it.";
                    return;
                }

                SaveFileDialog dlg = new()
                {
                    FileName = "WPinternals flashing profiles",
                    DefaultExt = ".xml",
                    Filter = "Flashing profiles (.xml)|*.xml"
                };

                if (dlg.ShowDialog() != true)
                {
                    return;
                }

                try
                {
                    FlashProfileStatusText = "Exported " + FlashProfileStore.Count(FlashProfileStore.Export(dlg.FileName)) + " to " + dlg.FileName;
                }
                catch (Exception Ex)
                {
                    LogFile.LogException(Ex, LogType.FileAndConsole);
                    FlashProfileStatusText = "Error: The flashing profiles were not exported. " + Ex.Message;
                }
            });

            ImportFlashProfilesCommand = new DelegateCommand(() =>
            {
                OpenFileDialog dlg = new()
                {
                    DefaultExt = ".xml",
                    Filter = "Flashing profiles (.xml)|*.xml"
                };

                if (dlg.ShowDialog() != true)
                {
                    return;
                }

                try
                {
                    FlashProfileStatusText = FlashProfileStore.Describe(FlashProfileStore.Import(dlg.FileName)) + " " + FlashProfileStore.Totals();
                }
                catch (WPinternalsException Ex)
                {
                    FlashProfileStatusText = $"Error: {Ex.Message}. {Ex.SubMessage}";
                }
                catch (Exception Ex)
                {
                    LogFile.LogException(Ex, LogType.FileAndConsole);
                    FlashProfileStatusText = "Error: The flashing profiles were not imported.";
                }
            });

            ImportEmergencyCommand = new DelegateCommand(() =>
            {
                FolderSelectDialog dlg = new()
                {
                    Title = "Select the folder with emergency files"
                };

                if (!dlg.ShowDialog())
                {
                    LastEmergencyStatusText = null;
                    return;
                }

                string FolderPath = dlg.FileName;
                LastEmergencyStatusText = "Importing emergency files...";

                // Every programmer is read to get its root key hash, so keep this off the UI thread.
                Task.Run(() =>
                {
                    try
                    {
                        LastEmergencyStatusText = EmergencyFileImporter.Describe(EmergencyFileImporter.ImportFolder(FolderPath));
                    }
                    catch (WPinternalsException Ex)
                    {
                        LastEmergencyStatusText = $"Error: {Ex.Message}. {Ex.SubMessage}";
                    }
                    catch (Exception Ex)
                    {
                        LogFile.LogException(Ex, LogType.FileAndConsole);
                        LastEmergencyStatusText = "Error: The emergency files were not imported.";
                    }
                });
            });
        }

        private string _FlashProfileStatusText = FlashProfileStore.Summary();
        public string FlashProfileStatusText
        {
            get
            {
                return _FlashProfileStatusText;
            }
            set
            {
                _FlashProfileStatusText = value;
                OnPropertyChanged(nameof(FlashProfileStatusText));
            }
        }

        private string _LastEmergencyStatusText = null;
        public string LastEmergencyStatusText
        {
            get
            {
                return _LastEmergencyStatusText;
            }
            set
            {
                _LastEmergencyStatusText = value;
                OnPropertyChanged(nameof(LastEmergencyStatusText));
            }
        }

        private string _SearchStatusText = null;
        public string SearchStatusText
        {
            get
            {
                return _SearchStatusText;
            }
            set
            {
                _SearchStatusText = value;
                OnPropertyChanged(nameof(SearchStatusText));
            }
        }

        private string _LastFFUStatusText = null;
        public string LastFFUStatusText
        {
            get
            {
                return _LastFFUStatusText;
            }
            set
            {
                _LastFFUStatusText = value;
                OnPropertyChanged(nameof(LastFFUStatusText));
            }
        }

        private string _LastSecWIMStatusText = null;
        public string LastSecWIMStatusText
        {
            get
            {
                return _LastSecWIMStatusText;
            }
            set
            {
                _LastSecWIMStatusText = value;
                OnPropertyChanged(nameof(LastSecWIMStatusText));
            }
        }

        private void UpdateDownloadSpeeds()
        {
            foreach (DownloadEntry Entry in DownloadList)
            {
                Entry.UpdateSpeed();
            }
        }

        private void Notifier_NewDeviceArrived(ArrivalEventArgs Args)
        {
            EvaluateViewState();
        }

        private static readonly HttpClient FileLengthClient = CreateFileLengthClient();

        private static HttpClient CreateFileLengthClient()
        {
            HttpClient Client = new(new SocketsHttpHandler() { MaxConnectionsPerServer = 10 });
            LumiaDbModel.SetUserAgent(Client);
            return Client;
        }

        internal static long GetFileLengthFromURL(string URL)
        {
            Uri Address = new(URL);

            if (Address.IsFile)
            {
                return new FileInfo(Address.LocalPath).Length;
            }

            if ((Address.Scheme != Uri.UriSchemeHttp) && (Address.Scheme != Uri.UriSchemeHttps))
            {
                return 0;
            }

            using HttpRequestMessage Request = new(HttpMethod.Head, Address);
            using HttpResponseMessage Response = FileLengthClient.Send(Request);
            Response.EnsureSuccessStatusCode();
            return Response.Content.Headers.ContentLength ?? 0;
        }

        internal static string GetFileNameFromURL(string URL)
        {
            string FileName = Path.GetFileName(URL);
            int End = FileName.IndexOf('?');
            if (End >= 0)
            {
                FileName = FileName.Substring(0, End);
            }

            return FileName;
        }

        private enum FoundKind
        {
            Ffu,
            Emergency,
            Sbl3
        }

        private sealed class FoundFile
        {
            internal FoundKind Kind;
            internal string Name;
            internal string URL;
        }

        // A size lookup is a request per file, so it is only done for a short list of results.
        private const int MaxSizeLookups = 10;

        // Looks the phone up in the LumiaDB catalog. Call this on a worker thread: the first call downloads the catalog.
        private List<FoundFile> FindFiles(out string Status)
        {
            return FindFiles(out Status, out _);
        }

        // IsOtherVariant: LumiaDB has no FFU for the product code, and the FFUs of the other variants of the phone type are given instead
        private List<FoundFile> FindFiles(out string Status, out bool IsOtherVariant)
        {
            Status = null;
            IsOtherVariant = false;
            List<FoundFile> Found = [];

            ProductType = LumiaDbModel.NormalizeProductType(ProductType);
            if (ProductType == null)
            {
                Status = "Fill in the product type of the phone, for example RM-1085.";
                return Found;
            }

            LumiaDbDevice Device = LumiaDbModel.FindDevice(LumiaDbModel.GetCatalog(), ProductType);
            if (Device == null)
            {
                Status = "LumiaDB has no files for " + ProductType + ".";
                return Found;
            }

            List<LumiaDbFirmware> Firmwares = LumiaDbModel.FindFirmwares(Device, ProductCode);
            if ((Firmwares.Count == 0) && !string.IsNullOrWhiteSpace(ProductCode))
            {
                Firmwares = LumiaDbModel.FindFallbackFirmwares(Device);
                IsOtherVariant = Firmwares.Count > 0;
            }

            foreach (LumiaDbFirmware Firmware in Firmwares)
            {
                // The OS text reads like "Windows Phone 8.1 Update 2 - 8.10.15148". The version at the end is enough here.
                string OS = Firmware.OS == null ? null : Firmware.OS[(Firmware.OS.LastIndexOf(" - ") + 1)..].TrimStart('-', ' ');
                Found.Add(new FoundFile { Kind = FoundKind.Ffu, Name = Firmware.FfuFileName + (OS == null ? "" : "  (" + OS + ")"), URL = LumiaDbModel.GetFfuUrl(Device, Firmware) });
            }

            if (IsOtherVariant)
            {
                Status = "LumiaDB has no FFU for product code " + ProductCode.Trim() + ". These are the FFUs of the other variants of " + ProductType + ", the most general one first.";
            }
            else if (Found.Count == 0)
            {
                Status = "LumiaDB has no FFU for " + ProductType + ".";
            }

            string EmergencyUrl = LumiaDbModel.GetEmergencyUrl(Device);
            if (EmergencyUrl != null)
            {
                Found.Add(new FoundFile { Kind = FoundKind.Emergency, Name = ProductType + " emergency-files", URL = EmergencyUrl });
            }

            string Sbl3Url = LumiaDbModel.GetSbl3Url(Device);
            if (Sbl3Url != null)
            {
                Found.Add(new FoundFile { Kind = FoundKind.Sbl3, Name = "Engineering SBL3 (" + GetFileNameFromURL(Sbl3Url) + ")", URL = Sbl3Url });
            }

            return Found;
        }

        private Action<string[], object> CallbackFor(FoundKind Kind)
        {
            return Kind switch
            {
                FoundKind.Ffu => FFUDownloaded,
                FoundKind.Emergency => EmergencyDownloaded,
                _ => Sbl3Downloaded
            };
        }

        private void Search()
        {
            if (IsSearching)
            {
                return;
            }

            IsSearching = true;

            SynchronizationContext UIContext = SynchronizationContext.Current;
            SearchResultList.Clear();
            SearchStatusText = "Searching LumiaDB...";

            new Thread(() =>
            {
                List<FoundFile> Found = [];
                string Status;

                try
                {
                    Found = FindFiles(out Status);
                }
                catch (Exception ex)
                {
                    LogFile.LogException(ex, LogType.FileOnly);
                    Status = "LumiaDB could not be reached: " + ex.Message;
                }

                UIContext.Post(s =>
                {
                    foreach (FoundFile File in Found)
                    {
                        SearchResultList.Add(new SearchResult(File.Name, File.URL, ProductType, CallbackFor(File.Kind), ProductType, Found.Count <= MaxSizeLookups) { IsFfu = File.Kind == FoundKind.Ffu });
                    }

                    SearchStatusText = Status;
                    IsSearching = false;
                }, null);
            }).Start();
        }

        // PartialFfu is for an FFU-image: only the part that unlocking and Mass Storage mode need is fetched, and the result is a partial FFU.
        internal void Download(string URL, string Category, Action<string[], object> Callback, object State = null, bool PartialFfu = false)
        {
            string Folder = Category == null ? DownloadFolder : Path.Combine(DownloadFolder, Category);
            DownloadList.Add(new DownloadEntry(URL, Folder, null, Callback, State, PartialFfu));
        }

        internal void Download(string[] URLs, string Category, Action<string[], object> Callback, object State = null)
        {
            string Folder = Category == null ? DownloadFolder : Path.Combine(DownloadFolder, Category);
            foreach (string URL in URLs)
            {
                DownloadList.Add(new DownloadEntry(URL, Folder, URLs, Callback, State));
            }
        }

        // The newest FFU for the product code, plus the emergency files. Not every FFU of the product type.
        private void DownloadAll()
        {
            SynchronizationContext UIContext = SynchronizationContext.Current;
            SearchStatusText = "Searching LumiaDB...";

            new Thread(() =>
            {
                List<FoundFile> Wanted = [];
                string Status;

                try
                {
                    List<FoundFile> Found = FindFiles(out Status, out bool IsOtherVariant);
                    bool HasProductCode = !string.IsNullOrWhiteSpace(ProductCode);

                    Wanted.AddRange(Found.Where(f => f.Kind == FoundKind.Emergency));
                    if (HasProductCode)
                    {
                        Wanted.AddRange(Found.Where(f => f.Kind == FoundKind.Ffu).Take(1));
                        if (IsOtherVariant)
                        {
                            Status = "LumiaDB has no FFU for product code " + ProductCode.Trim() + ". The FFU of another variant of " + ProductType + " is downloaded instead: " + Found.First(f => f.Kind == FoundKind.Ffu).Name;
                        }
                    }
                    else if (Found.Any(f => f.Kind == FoundKind.Ffu))
                    {
                        Status = "Only the emergency files are downloaded. Fill in the product code to have the FFU picked as well, or use Search and choose one.";
                    }
                }
                catch (Exception ex)
                {
                    LogFile.LogException(ex, LogType.FileOnly);
                    Status = "LumiaDB could not be reached: " + ex.Message;
                }

                UIContext.Post(s =>
                {
                    foreach (FoundFile File in Wanted)
                    {
                        Download(File.URL, ProductType, CallbackFor(File.Kind), ProductType, (File.Kind == FoundKind.Ffu) && PartialFfuDownload);
                    }

                    SearchStatusText = Status;
                }, null);
            }).Start();
        }

        private void DownloadSelected()
        {
            foreach (SearchResult Result in SearchResultList.Where(r => r.IsSelected))
            {
                if (Result.IsFfu && PartialFfuDownload)
                {
                    Download(Result.URLs[0], Result.Category, Result.Callback, Result.State, true);
                }
                else
                {
                    App.DownloadManager.Download(Result.URLs, Result.Category, Result.Callback, Result.State);
                }
            }
        }

        private void FFUDownloaded(string[] Files, object State)
        {
            // AddFfuToRepository logs a file it cannot read instead of throwing, so look whether it got in.
            App.Config.AddFfuToRepository(Files[0]);

            bool Added = App.Config.FFURepository.Any(e => string.Equals(e.Path, Files[0], StringComparison.CurrentCultureIgnoreCase));
            if (!Added)
            {
                SearchStatusText = "Error: \"" + Path.GetFileName(Files[0]) + "\" was downloaded, but could not be added to the repository.";
            }
            else if (Files[0].EndsWith(PartialFfu.Extension, StringComparison.OrdinalIgnoreCase))
            {
                SearchStatusText = "\"" + Path.GetFileName(Files[0]) + "\" was added to the repository. It holds the part of the FFU-file that unlocking and Mass Storage mode need.";
            }
            else
            {
                SearchStatusText = "\"" + Path.GetFileName(Files[0]) + "\" was added to the repository.";
            }
        }

        // LumiaDB packs the emergency files of a product type in one zip. It lands in the folder named after the product type.
        private void EmergencyDownloaded(string[] Files, object State)
        {
            try
            {
                string Folder = Path.GetDirectoryName(Files[0]);
                ZipFile.ExtractToDirectory(Files[0], Folder, true);
                SearchStatusText = EmergencyFileImporter.Describe(EmergencyFileImporter.ImportFolder(Folder));
            }
            catch (Exception ex)
            {
                LogFile.LogException(ex, LogType.FileAndConsole);
                SearchStatusText = "Error: The emergency files were downloaded, but could not be unpacked.";
            }
        }

        // There is no repository for these. The unlock screen asks for the file.
        private void Sbl3Downloaded(string[] Files, object State)
        {
            LogFile.Log("Engineering SBL3 saved: " + Files[0], LogType.FileAndConsole);
            SearchStatusText = "Engineering SBL3 saved to " + Files[0];
        }

        public ObservableCollection<DownloadEntry> DownloadList { get; } = [];
        public ObservableCollection<SearchResult> SearchResultList { get; } = [];

        private DelegateCommand _DownloadSelectedCommand = null;
        public DelegateCommand DownloadSelectedCommand
        {
            get
            {
                return _DownloadSelectedCommand ??= new DelegateCommand(() => DownloadSelected());
            }
        }

        private DelegateCommand _SearchCommand = null;
        public DelegateCommand SearchCommand
        {
            get
            {
                return _SearchCommand ??= new DelegateCommand(() => Search());
            }
        }

        private DelegateCommand _DownloadAllCommand = null;
        public DelegateCommand DownloadAllCommand
        {
            get
            {
                return _DownloadAllCommand ??= new DelegateCommand(() => DownloadAll());
            }
        }

        // On: of an FFU-file only the part that unlocking and Mass Storage mode need is downloaded.
        private bool _PartialFfuDownload = true;
        public bool PartialFfuDownload
        {
            get
            {
                return _PartialFfuDownload;
            }
            set
            {
                if (_PartialFfuDownload != value)
                {
                    _PartialFfuDownload = value;
                    Registry.SetValue(@"HKEY_CURRENT_USER\Software\WPInternals", "PartialFfuDownload", value ? 1 : 0, RegistryValueKind.DWord);
                    OnPropertyChanged(nameof(PartialFfuDownload));
                }
            }
        }

        public string ShareFlashResultsDetails => SharedFlashProfiles.ShareQuestion;

        // Not asked yet counts as off here. The question comes before the first custom flash.
        public bool ShareFlashResults
        {
            get
            {
                return SharedFlashProfiles.ShareResults == true;
            }
            set
            {
                if (ShareFlashResults != value)
                {
                    SharedFlashProfiles.ShareResults = value;
                    OnPropertyChanged(nameof(ShareFlashResults));
                }
            }
        }

        private string _DownloadFolder = null;
        public string DownloadFolder
        {
            get
            {
                return _DownloadFolder;
            }
            set
            {
                if (_DownloadFolder != value)
                {
                    _DownloadFolder = value;

                    try
                    {
                        Directory.CreateDirectory(_DownloadFolder);
                    }
                    catch (Exception ex)
                    {
                        LogFile.LogException(ex, LogType.FileOnly);
                    }
                    if (!Directory.Exists(_DownloadFolder))
                    {
                        _DownloadFolder = @"C:\ProgramData\WPinternals\Repository";
                        Directory.CreateDirectory(_DownloadFolder);
                    }

                    RegistryKey Key = Registry.CurrentUser.OpenSubKey(@"Software\WPInternals", true);

                    if (_DownloadFolder == null)
                    {
                        if (Key.GetValue("DownloadFolder") != null)
                        {
                            Key.DeleteValue("DownloadFolder");
                        }
                    }
                    else
                    {
                        Key.SetValue("DownloadFolder", _DownloadFolder);
                    }

                    Key.Close();

                    OnPropertyChanged(nameof(DownloadFolder));
                }
            }
        }

        private string _ProductCode = null;
        public string ProductCode
        {
            get
            {
                return _ProductCode;
            }
            set
            {
                if (_ProductCode != value)
                {
                    _ProductCode = value;

                    OnPropertyChanged(nameof(ProductCode));
                }
            }
        }

        private string _ProductType = null;
        public string ProductType
        {
            get
            {
                return _ProductType;
            }
            set
            {
                if (_ProductType != value)
                {
                    _ProductType = value;

                    OnPropertyChanged(nameof(ProductType));
                }
            }
        }

        private string _FirmwareVersion = null;
        public string FirmwareVersion
        {
            get
            {
                return _FirmwareVersion;
            }
            set
            {
                if (_FirmwareVersion != value)
                {
                    _FirmwareVersion = value;

                    OnPropertyChanged(nameof(FirmwareVersion));
                }
            }
        }

        internal override async void EvaluateViewState()
        {
            if (IsSwitchingInterface)
            {
                return;
            }

            if (!IsActive)
            {
                return;
            }

            if (Notifier.CurrentInterface == PhoneInterfaces.Lumia_Flash)
            {
                LumiaFlashAppPhoneInfo FlashAppInfo = ((LumiaFlashAppModel)Notifier.CurrentModel).ReadPhoneInfo(ExtendedInfo: true);
                FirmwareVersion = FlashAppInfo.Firmware;

                IsSwitchingInterface = true;

                try
                {
                    bool ModernFlashApp = ((LumiaFlashAppModel)Notifier.CurrentModel).ReadPhoneInfo().FlashAppProtocolVersionMajor >= 2;
                    if (ModernFlashApp)
                    {
                        ((LumiaFlashAppModel)Notifier.CurrentModel).SwitchToPhoneInfoAppContext();
                    }
                    else
                    {
                        ((LumiaFlashAppModel)Notifier.CurrentModel).SwitchToPhoneInfoAppContextLegacy();
                    }

                    if (Notifier.CurrentInterface != PhoneInterfaces.Lumia_PhoneInfo)
                    {
                        await Notifier.WaitForArrival();
                    }

                    if (Notifier.CurrentInterface != PhoneInterfaces.Lumia_PhoneInfo)
                    {
                        throw new WPinternalsException("Unexpected Mode");
                    }

                    LumiaPhoneInfoAppModel LumiaPhoneInfoModel = (LumiaPhoneInfoAppModel)Notifier.CurrentModel;
                    LumiaPhoneInfoAppPhoneInfo Info = LumiaPhoneInfoModel.ReadPhoneInfo();
                    ProductType = Info.Type;
                    ProductCode = Info.ProductCode;

                    ModernFlashApp = Info.PhoneInfoAppVersionMajor >= 2;
                    if (ModernFlashApp)
                    {
                        LumiaPhoneInfoModel.SwitchToFlashAppContext();
                    }
                    else
                    {
                        LumiaPhoneInfoModel.ContinueBoot();
                    }

                    if (Notifier.CurrentInterface != PhoneInterfaces.Lumia_Flash)
                    {
                        await Notifier.WaitForArrival();
                    }

                    if (Notifier.CurrentInterface != PhoneInterfaces.Lumia_Flash)
                    {
                        throw new WPinternalsException("Unexpected Mode");
                    }
                }
                catch (Exception ex)
                {
                    LogFile.LogException(ex);
                }

                IsSwitchingInterface = false;
            }
            else if (Notifier.CurrentInterface == PhoneInterfaces.Lumia_PhoneInfo)
            {
                LumiaPhoneInfoAppModel LumiaPhoneInfoModel = (LumiaPhoneInfoAppModel)Notifier.CurrentModel;
                LumiaPhoneInfoAppPhoneInfo Info = LumiaPhoneInfoModel.ReadPhoneInfo();
                ProductType = Info.Type;
                ProductCode = Info.ProductCode;

                IsSwitchingInterface = true;

                bool ModernFlashApp = Info.PhoneInfoAppVersionMajor >= 2;
                if (ModernFlashApp)
                {
                    LumiaPhoneInfoModel.SwitchToFlashAppContext();
                }
                else
                {
                    LumiaPhoneInfoModel.ContinueBoot();
                }

                if (Notifier.CurrentInterface != PhoneInterfaces.Lumia_Flash)
                {
                    await Notifier.WaitForArrival();
                }

                if (Notifier.CurrentInterface != PhoneInterfaces.Lumia_Flash)
                {
                    throw new WPinternalsException("Unexpected Mode");
                }

                LumiaFlashAppPhoneInfo FlashAppInfo = ((LumiaFlashAppModel)Notifier.CurrentModel).ReadPhoneInfo(ExtendedInfo: true);
                FirmwareVersion = FlashAppInfo.Firmware;

                ModernFlashApp = FlashAppInfo.FlashAppProtocolVersionMajor >= 2;
                if (ModernFlashApp)
                {
                    ((LumiaFlashAppModel)Notifier.CurrentModel).SwitchToPhoneInfoAppContext();
                }
                else
                {
                    ((LumiaFlashAppModel)Notifier.CurrentModel).SwitchToPhoneInfoAppContextLegacy();
                }

                if (Notifier.CurrentInterface != PhoneInterfaces.Lumia_PhoneInfo)
                {
                    await Notifier.WaitForArrival();
                }

                if (Notifier.CurrentInterface != PhoneInterfaces.Lumia_PhoneInfo)
                {
                    throw new WPinternalsException("Unexpected Mode");
                }

                IsSwitchingInterface = false;
            }
            else if (Notifier.CurrentInterface == PhoneInterfaces.Lumia_Normal)
            {
                NokiaCareSuiteModel LumiaNormalModel = (NokiaCareSuiteModel)Notifier.CurrentModel;
                string TempProductType = LumiaNormalModel.ExecuteJsonMethodAsString("ReadManufacturerModelName", "ManufacturerModelName"); // RM-821_eu_denmark_251
                if (TempProductType.Contains('_'))
                {
                    TempProductType = TempProductType.Substring(0, TempProductType.IndexOf('_'));
                }

                ProductType = TempProductType;
                ProductCode = LumiaNormalModel.ExecuteJsonMethodAsString("ReadProductCode", "ProductCode"); // 059Q9D7

                FirmwareVersion = LumiaNormalModel.ExecuteJsonMethodAsString("ReadSwVersion", "SwVersion");
            }
        }
        public DelegateCommand AddFFUCommand { get; } = null;
        public DelegateCommand AddSecWIMCommand { get; } = null;
        public DelegateCommand ImportEmergencyCommand { get; } = null;
        public DelegateCommand ExportFlashProfilesCommand { get; } = null;
        public DelegateCommand ImportFlashProfilesCommand { get; } = null;
    }

    internal enum DownloadStatus
    {
        Downloading,
        Ready,
        Failed
    };

    internal class DownloadEntry : INotifyPropertyChanged, IProgress<GeneralDownloadProgress>
    {
        private readonly SynchronizationContext UIContext;
        public event PropertyChangedEventHandler PropertyChanged = delegate { };
        internal Action<string[], object> Callback;
        internal object State;
        internal string URL;
        internal string[] URLCollection;
        internal string Folder;
        //internal HttpClient Client;
        internal HttpDownloader Client;
        internal long SpeedIndex = -1;
        internal long[] Speeds = new long[10];
        internal long LastBytesReceived;
        internal long BytesReceived;
        private readonly bool PartialFfu;
        private string ResultPath;
        private string FailureText;
        private bool ProgressSeen;
        private readonly Stopwatch SpeedClock = Stopwatch.StartNew();

        internal DownloadEntry(string URL, string Folder, string[] URLCollection, Action<string[], object> Callback, object State, bool PartialFfu = false)
        {
            this.PartialFfu = PartialFfu;
            UIContext = SynchronizationContext.Current;
            this.URL = URL;
            this.Callback = Callback;
            this.State = State;
            this.URLCollection = URLCollection;
            this.Folder = Folder;
            Directory.CreateDirectory(Folder);
            Name = DownloadsViewModel.GetFileNameFromURL(URL);
            Uri Uri = new(URL);
            Status = DownloadStatus.Downloading;
            new Thread(() =>
            {
                if (PartialFfu)
                {
                    try
                    {
                        ResultPath = PartialFfuDownloader.Download(URL, Folder, (Done, Total) =>
                        {
                            Size = Total;
                            Client_DownloadProgressChanged(new HttpClientDownloadProgress(Done, Total));
                        });
                        Client_DownloadFileCompleted(false);
                    }
                    catch (Exception Ex)
                    {
                        Exception Cause = Ex is AggregateException Aggregate ? Aggregate.Flatten().InnerException : Ex;
                        LogFile.LogException(Cause, LogType.FileOnly);
                        FailureText = "Error: The needed part of \"" + Name + "\" could not be downloaded. " + Cause.Message + (Cause is WPinternalsException Detailed && Detailed.SubMessage != null ? ". " + Detailed.SubMessage : "");
                        Client_DownloadFileCompleted(true);
                    }

                    return;
                }

                Size = DownloadsViewModel.GetFileLengthFromURL(URL);

                //Client = new HttpClient();

                //_ = Client.DownloadFileAsync(Uri, Path.Combine(Folder, DownloadsViewModel.GetFileNameFromURL(Uri.LocalPath)), Client_DownloadProgressChanged, Client_DownloadFileCompleted);

                Client = new(Folder, 4, false);

                _ = Client.DownloadAsync([new FileDownloadInformation(URL, DownloadsViewModel.GetFileNameFromURL(Uri.LocalPath), Size, null, null)], this);
            }).Start();
        }

        public void Report(GeneralDownloadProgress e)
        {
            foreach (FileDownloadStatus status in e.DownloadedStatus)
            {
                if (status == null)
                {
                    continue;
                }

                if (status.FileStatus == FileStatus.Failed || status.FileStatus == FileStatus.Expired)
                {
                    FailureText = status.FileStatus == FileStatus.Expired
                        ? "Error: \"" + Name + "\" is not on the server."
                        : "Error: \"" + Name + "\" could not be downloaded. Start the download again to go on where it stopped.";
                    Client_DownloadFileCompleted(true);
                }

                if (status.FileStatus == FileStatus.Completed)
                {
                    Client_DownloadFileCompleted(false);
                }

                if (status.FileStatus == FileStatus.Downloading)
                {
                    Client_DownloadProgressChanged(new HttpClientDownloadProgress(status.DownloadedBytes, status.File.FileSize));
                }
            }
        }

        private void Client_DownloadFileCompleted(bool Error)
        {
            void Finish()
            {
                Status = Error ? DownloadStatus.Failed : DownloadStatus.Ready;
                App.DownloadManager.DownloadList.Remove(this);
                if (Error && (FailureText != null))
                {
                    App.DownloadManager.SearchStatusText = FailureText;
                }

                if (Status == DownloadStatus.Ready)
                {
                    if (URLCollection?.Any(c => App.DownloadManager.DownloadList.Any(d => d.URL == c)) != true) // if there are no files left to download from this collection, then call the callback-function.
                    {
                        Client?.Dispose();
                        Client = null;

                        string[] Files;
                        if (URLCollection == null)
                        {
                            Files = new string[1];
                            Files[0] = ResultPath ?? Path.Combine(Folder, DownloadsViewModel.GetFileNameFromURL(URL));
                        }
                        else
                        {
                            Files = new string[URLCollection.Length];
                            for (int i = 0; i < URLCollection.Length; i++)
                            {
                                Files[i] = Path.Combine(Folder, DownloadsViewModel.GetFileNameFromURL(URLCollection[i]));
                            }
                        }

                        Callback(Files, State);
                    }
                }
            }

            if (UIContext == null)
            {
                Finish();
            }
            else
            {
                UIContext?.Post(d => Finish(), null);
            }
        }

        private void Client_DownloadProgressChanged(HttpClientDownloadProgress e)
        {
            // Reports arrive on pool threads and can overtake each other, so only move forward.
            lock (Speeds)
            {
                if (ProgressSeen && (e.BytesReceived < BytesReceived))
                {
                    return;
                }

                BytesReceived = e.BytesReceived;
                ProgressSeen = true;
                Progress = e.ProgressPercentage;
            }
        }

        // Called once a second. The speed is the average of the last ten samples.
        internal void UpdateSpeed()
        {
            long Received;
            lock (Speeds)
            {
                if (!ProgressSeen)
                {
                    return; // Nothing has arrived yet
                }

                Received = BytesReceived;
            }

            double Seconds = SpeedClock.Elapsed.TotalSeconds;
            SpeedClock.Restart();

            // The first sample only sets the starting point. A resumed download starts with what is already on disk, and that is not speed.
            if ((SpeedIndex >= 0) && (Seconds > 0))
            {
                Speeds[SpeedIndex % 10] = (long)((Received - LastBytesReceived) / Seconds);
                int Count = (int)Math.Min(SpeedIndex + 1, 10);
                long Sum = 0;
                for (int i = 0; i < Count; i++)
                {
                    Sum += Speeds[i];
                }

                Speed = Sum / Count;
                TimeLeft = ((Speed < 1000) || (Size <= Received)) ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds((Size - Received) / Speed);
            }

            LastBytesReceived = Received;
            SpeedIndex++;
        }

        protected void OnPropertyChanged(string propertyName)
        {
            if (this.PropertyChanged != null)
            {
                if (SynchronizationContext.Current == UIContext)
                {
                    PropertyChanged(this, new PropertyChangedEventArgs(propertyName));
                }
                else
                {
                    UIContext.Post((s) => PropertyChanged(this, new PropertyChangedEventArgs(propertyName)), null);
                }
            }
        }

        private DownloadStatus _Status;
        public DownloadStatus Status
        {
            get
            {
                return _Status;
            }
            set
            {
                if (_Status != value)
                {
                    _Status = value;
                    OnPropertyChanged(nameof(Status));
                }
            }
        }

        private string _Name;
        public string Name
        {
            get
            {
                return _Name;
            }
            set
            {
                if (_Name != value)
                {
                    _Name = value;
                    OnPropertyChanged(nameof(Name));
                }
            }
        }

        private long _Size;
        public long Size
        {
            get
            {
                return _Size;
            }
            set
            {
                if (_Size != value)
                {
                    _Size = value;
                    OnPropertyChanged(nameof(Size));
                }
            }
        }

        private TimeSpan _TimeLeft = Timeout.InfiniteTimeSpan;
        public TimeSpan TimeLeft
        {
            get
            {
                return _TimeLeft;
            }
            set
            {
                if (_TimeLeft != value)
                {
                    _TimeLeft = value;
                    OnPropertyChanged(nameof(TimeLeft));
                }
            }
        }

        private double _Speed;
        public double Speed
        {
            get
            {
                return _Speed;
            }
            set
            {
                if (_Speed != value)
                {
                    _Speed = value;
                    OnPropertyChanged(nameof(Speed));
                }
            }
        }

        private int _Progress;
        public int Progress
        {
            get
            {
                return _Progress;
            }
            set
            {
                if (_Progress != value)
                {
                    _Progress = value;
                    OnPropertyChanged(nameof(Progress));
                }
            }
        }
    }

    internal class SearchResult : INotifyPropertyChanged
    {
        private readonly SynchronizationContext UIContext;
        public event PropertyChangedEventHandler PropertyChanged;
        internal string[] URLs;
        internal Action<string[], object> Callback;
        internal object State;
        internal string Category;
        internal bool IsFfu;

        internal SearchResult(string URL, string Category, Action<string[], object> Callback, object State)
        {
            UIContext = SynchronizationContext.Current;
            URLs = new string[1];
            URLs[0] = URL;
            Name = DownloadsViewModel.GetFileNameFromURL(URL);
            this.Callback = Callback;
            this.State = State;
            this.Category = Category;
            GetSize();
        }

        internal SearchResult(string Name, string[] URLs, string Category, Action<string[], object> Callback, object State)
        {
            UIContext = SynchronizationContext.Current;
            this.URLs = URLs;
            this.Name = Name;
            this.Callback = Callback;
            this.State = State;
            this.Category = Category;
            GetSize();
        }

        internal SearchResult(string Name, string URL, string Category, Action<string[], object> Callback, object State, bool FetchSize = true)
        {
            UIContext = SynchronizationContext.Current;
            URLs = new string[1];
            URLs[0] = URL;
            this.Name = Name;
            this.Callback = Callback;
            this.State = State;
            this.Category = Category;

            if (FetchSize)
            {
                GetSize();
            }
        }

        private void GetSize()
        {
            new Thread(() =>
            {
                long CalcSize = 0;
                foreach (string URL in URLs)
                {
                    CalcSize += DownloadsViewModel.GetFileLengthFromURL(URL);
                }
                Size = CalcSize;
            }).Start();
        }

        protected void OnPropertyChanged(string propertyName)
        {
            if (this.PropertyChanged != null)
            {
                if (SynchronizationContext.Current == UIContext)
                {
                    PropertyChanged(this, new PropertyChangedEventArgs(propertyName));
                }
                else
                {
                    UIContext.Post((s) => PropertyChanged(this, new PropertyChangedEventArgs(propertyName)), null);
                }
            }
        }

        private string _Name;
        public string Name
        {
            get
            {
                return _Name;
            }
            set
            {
                if (_Name != value)
                {
                    _Name = value;
                    OnPropertyChanged(nameof(Name));
                }
            }
        }

        private long _Size;
        public long Size
        {
            get
            {
                return _Size;
            }
            set
            {
                if (_Size != value)
                {
                    _Size = value;
                    OnPropertyChanged(nameof(Size));
                }
            }
        }

        private bool _IsSelected;
        public bool IsSelected
        {
            get
            {
                return _IsSelected;
            }
            set
            {
                if (_IsSelected != value)
                {
                    _IsSelected = value;
                    OnPropertyChanged(nameof(IsSelected));
                }
            }
        }
    }

    public class HttpClientDownloadProgress
    {
        //
        // Summary:
        //     Gets the asynchronous task progress percentage.
        //
        // Returns:
        //     A percentage value indicating the asynchronous task progress.
        public int ProgressPercentage { get; }

        //
        // Summary:
        //     Gets the number of bytes received.
        //
        // Returns:
        //     An System.Int64 value that indicates the number of bytes received.
        public long BytesReceived { get; }

        //
        // Summary:
        //     Gets the total number of bytes in a System.Net.WebClient data download operation.
        //
        // Returns:
        //     An System.Int64 value that indicates the number of bytes that will be received.
        public long TotalBytesToReceive { get; }

        internal HttpClientDownloadProgress(long BytesReceived, long TotalBytesToReceive)
        {
            this.TotalBytesToReceive = TotalBytesToReceive;
            this.BytesReceived = BytesReceived;
            ProgressPercentage = (int)Math.Round((float)BytesReceived / TotalBytesToReceive * 100f);
        }
    }

    public static class HttpClientProgressExtensions
    {
        public static async Task DownloadFileAsync(this HttpClient client, Uri address, string fileName, Action<HttpClientDownloadProgress> progress = null, Action<bool> completed = null, CancellationToken cancellationToken = default)
        {
            try
            {
                using FileStream destination = File.Create(fileName);
                using HttpResponseMessage response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead);
                long? contentLength = response.Content.Headers.ContentLength;
                using Stream download = await response.Content.ReadAsStreamAsync();

                if (progress is null || !contentLength.HasValue)
                {
                    await download.CopyToAsync(destination);
                    completed?.Invoke(true);
                    return;
                }

                Progress<long> progressWrapper = new(totalBytes => progress(new HttpClientDownloadProgress(totalBytes, contentLength.Value)));
                await download.CopyToAsync(destination, 81920, progressWrapper, cancellationToken);

                completed?.Invoke(true);
            }
            catch (Exception ex)
            {
                LogFile.Log("An unexpected error happened", LogType.FileAndConsole);
                LogFile.Log(ex.GetType().ToString(), LogType.FileAndConsole);
                LogFile.Log(ex.Message, LogType.FileAndConsole);
                LogFile.Log(ex.StackTrace, LogType.FileAndConsole);

                completed?.Invoke(false);
            }
        }

        private static async Task CopyToAsync(this Stream source, Stream destination, int bufferSize, IProgress<long> progress = null, CancellationToken cancellationToken = default)
        {
            if (bufferSize < 0)
                throw new ArgumentOutOfRangeException(nameof(bufferSize));
            if (source is null)
                throw new ArgumentNullException(nameof(source));
            if (!source.CanRead)
                throw new InvalidOperationException($"'{nameof(source)}' is not readable.");
            if (destination == null)
                throw new ArgumentNullException(nameof(destination));
            if (!destination.CanWrite)
                throw new InvalidOperationException($"'{nameof(destination)}' is not writable.");

            byte[] buffer = new byte[bufferSize];
            long totalBytesRead = 0;
            int bytesRead;
            while ((bytesRead = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                totalBytesRead += bytesRead;
                progress?.Report(totalBytesRead);
            }
        }
    }

    public class DownloaderNameConvertor : IValueConverter
    {
        public object Convert(object value, Type targetType,
                              object parameter, CultureInfo culture)
        {
            return Path.GetFileNameWithoutExtension((string)value);
        }

        public object ConvertBack(object value, Type targetType,
                                  object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }

    public class DownloaderSizeConvertor : IValueConverter
    {
        public object Convert(object value, Type targetType,
                              object parameter, CultureInfo culture)
        {
            long? Size = value as long?;
            if (Size is null or 0)
            {
                return ""; // Not looked up
            }

            if (Size < 1024)
            {
                return Size + " B";
            }

            if (Size < (1024 * 1024))
            {
                return Math.Round((double)Size / 1024, 0) + " KB";
            }

            return Math.Round((double)Size / 1024 / 1024, 0) + " MB";
        }

        public object ConvertBack(object value, Type targetType,
                                  object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }

    public class DownloaderSpeedConvertor : IValueConverter
    {
        public object Convert(object value, Type targetType,
                              object parameter, CultureInfo culture)
        {
            return ((int)((double)value / 1024)).ToString() + " KB/s";
        }

        public object ConvertBack(object value, Type targetType,
                                  object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }

    public class DownloaderTimeRemainingConvertor : IValueConverter
    {
        public object Convert(object value, Type targetType,
                              object parameter, CultureInfo culture)
        {
            TimeSpan TimeLeft = (TimeSpan)value;
            if (TimeLeft == Timeout.InfiniteTimeSpan)
            {
                return "";
            }

            return TimeLeft.ToString(@"h\:mm\:ss");
        }

        public object ConvertBack(object value, Type targetType,
                                  object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }
}
