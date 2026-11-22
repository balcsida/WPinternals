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

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WPinternals.HelperClasses;
using WPinternals.Models.Lumia.NCSd;

namespace WPinternals
{
    // Create this class on the UI thread, after the main-window of the application is initialized.
    // It is necessary to create the object on the UI thread, because notification events to the View need to be fired on that thread.
    // The Model for this ViewModel communicates over USB and for that it uses the hWnd of the main window.
    // Therefore the main window must be created before the ViewModel is created.

    internal class NokiaNormalViewModel : ContextViewModel
    {
        private readonly NokiaCareSuiteModel CurrentModel;
        private readonly Action<PhoneInterfaces> RequestModeSwitch;

        internal NokiaNormalViewModel(NokiaCareSuiteModel CurrentModel, Action<PhoneInterfaces> RequestModeSwitch)
            : base()
        {
            this.CurrentModel = CurrentModel;
            this.RequestModeSwitch = RequestModeSwitch;

            SaveDeviceLogsCommand = new DelegateCommand(() =>
            {
                FolderSelectDialog dlg = new()
                {
                    Title = "Select a folder for the device logs"
                };

                if (dlg.ShowDialog())
                {
                    string FolderPath = dlg.FileName;
                    DeviceLogsStatus = "Reading device logs...";
                    Task.Run(() => SaveDeviceLogs(FolderPath));
                }
            });

            new Thread(() => StartLoadDeviceInfo()).Start();
        }

        private void StartLoadDeviceInfo()
        {
            try
            {
                Operator = CurrentModel.ExecuteJsonMethodAsString("ReadOperatorName", "OperatorName"); // 000-NL
                LogFile.Log("Operator: " + Operator);
                ManufacturerModelName = CurrentModel.ExecuteJsonMethodAsString("ReadManufacturerModelName", "ManufacturerModelName"); // RM-821_eu_denmark_251
                LogFile.Log("Manufacturer Model Name: " + ManufacturerModelName);
                ProductCode = CurrentModel.ExecuteJsonMethodAsString("ReadProductCode", "ProductCode"); // 059Q9D7
                LogFile.Log("Product Code: " + ProductCode);
                Firmware = CurrentModel.ExecuteJsonMethodAsString("ReadSwVersion", "SwVersion"); // 3051.40000.1349.0007
                LogFile.Log("Firmware: " + Firmware);
                HWID = CurrentModel.ExecuteJsonMethodAsString("ReadHwVersion", "HWVersion"); // 1002
                LogFile.Log("HWID: " + HWID);

                IMEI = CurrentModel.ExecuteJsonMethodAsString("ReadSerialNumber", new System.Collections.Generic.Dictionary<string, object>() { { "SubscriptionId", 0 } }, "SerialNumber"); // IMEI
                string IMEI2 = CurrentModel.ExecuteJsonMethodAsString("ReadSerialNumber", new System.Collections.Generic.Dictionary<string, object>() { { "SubscriptionId", 1 } }, "SerialNumber"); // IMEI 2

                if (!string.IsNullOrEmpty(IMEI2))
                {
                    IMEI += "\n" + IMEI2;
                }

                LogFile.Log("IMEI: " + IMEI);
                PublicID = CurrentModel.ExecuteJsonMethodAsBytes("ReadPublicId", "PublicId"); // 0x14 bytes: a5 e5 ...
                if (PublicID != null)
                {
                    LogFile.Log("Public ID: " + Converter.ConvertHexToString(PublicID, " "));
                }
                BluetoothMac = CurrentModel.ExecuteJsonMethodAsBytes("ReadBtId", "BtId"); // 6 bytes: bc c6 ...
                if (BluetoothMac != null)
                {
                    LogFile.Log("Bluetooth MAC: " + Converter.ConvertHexToString(BluetoothMac, " "));
                }
                WlanMac1 = CurrentModel.ExecuteJsonMethodAsBytes("ReadWlanMacAddress", "WlanMacAddress1"); // 6 bytes
                if (WlanMac1 != null)
                {
                    LogFile.Log("WLAN MAC 1: " + Converter.ConvertHexToString(WlanMac1, " "));
                }
                WlanMac2 = CurrentModel.ExecuteJsonMethodAsBytes("ReadWlanMacAddress", "WlanMacAddress2"); // 6 bytes
                if (WlanMac2 != null)
                {
                    LogFile.Log("WLAN MAC 2: " + Converter.ConvertHexToString(WlanMac2, " "));
                }
                WlanMac3 = CurrentModel.ExecuteJsonMethodAsBytes("ReadWlanMacAddress", "WlanMacAddress3"); // 6 bytes
                if (WlanMac3 != null)
                {
                    LogFile.Log("WLAN MAC 3: " + Converter.ConvertHexToString(WlanMac3, " "));
                }
                WlanMac4 = CurrentModel.ExecuteJsonMethodAsBytes("ReadWlanMacAddress", "WlanMacAddress4"); // 6 bytes
                if (WlanMac4 != null)
                {
                    LogFile.Log("WLAN MAC 4: " + Converter.ConvertHexToString(WlanMac4, " "));
                }

                bool? ProductionDone = CurrentModel.ExecuteJsonMethodAsBoolean("ReadProductionDoneState", "ProductionDone");
                IsBootloaderSecurityEnabled = ProductionDone == null
                    ? CurrentModel.ExecuteJsonMethodAsString("GetSecurityMode", "SecMode").Contains("Restricted", StringComparison.OrdinalIgnoreCase)
                    : CurrentModel.ExecuteJsonMethodAsString("GetSecurityMode", "SecMode").Contains("Restricted", StringComparison.OrdinalIgnoreCase) && (bool)CurrentModel.ExecuteJsonMethodAsBoolean("ReadProductionDoneState", "ProductionDone");

                LogFile.Log("Bootloader Security: " + ((bool)IsBootloaderSecurityEnabled ? "Enabled" : "Disabled"));
                IsSimLocked = CurrentModel.ExecuteJsonMethodAsBoolean("ReadSimlockActive", "SimLockActive");
                LogFile.Log("Simlock: " + ((bool)IsSimLocked ? "Active" : "Unlocked"));

                string BootPolicy = CurrentModel.ExecuteJsonMethodAsString("GetUefiCertificateStatus", "BootPolicy");
                string Db = CurrentModel.ExecuteJsonMethodAsString("GetUefiCertificateStatus", "Db");
                string Dbx = CurrentModel.ExecuteJsonMethodAsString("GetUefiCertificateStatus", "Dbx");
                string Kek = CurrentModel.ExecuteJsonMethodAsString("GetUefiCertificateStatus", "Kek");
                string Pk = CurrentModel.ExecuteJsonMethodAsString("GetUefiCertificateStatus", "Pk");

                this.BootPolicy = BootPolicy;
                LogFile.Log("Boot policy: " + BootPolicy);
                this.Db = Db;
                LogFile.Log("DB: " + Db);
                this.Dbx = Dbx;
                LogFile.Log("DBX: " + Dbx);
                this.Kek = Kek;
                LogFile.Log("KEK: " + Kek);
                this.Pk = Pk;
                LogFile.Log("PK: " + Pk);
            }
            catch (Exception ex)
            {
                LogFile.LogException(ex, LogType.FileOnly);
            }

            LoadExtendedInfo();
        }

        // Read-outs that not every firmware has. A phone that does not know a command answers with an error and the row stays "Not reported".
        // These come after the basic info, so a phone that is slow to answer them does not hold up the rest of the page.
        private void LoadExtendedInfo()
        {
            try
            {
                ProductType = CurrentModel.ExecuteJsonMethodAsSingleValue("ReadTypeDesignator"); // RM-821
                LogFile.Log("Product type: " + ProductType);

                UefiSecureBoot = FlagText(CurrentModel.ExecuteJsonMethodAsSingleBoolean("ReadUefiSecureBootEnabled"), "Enabled", "Disabled");
                LogFile.Log("UEFI Secure Boot: " + UefiSecureBoot);
                PlatformSecureBoot = FlagText(CurrentModel.ExecuteJsonMethodAsSingleBoolean("ReadPlatformSecureBootEnabled"), "Enabled", "Disabled");
                LogFile.Log("Platform Secure Boot: " + PlatformSecureBoot);
                SecureFfu = FlagText(CurrentModel.ExecuteJsonMethodAsSingleBoolean("ReadSecureFfuEnabled"), "Enabled", "Disabled");
                LogFile.Log("Secure FFU: " + SecureFfu);
                Debugging = FlagText(CurrentModel.ExecuteJsonMethodAsSingleBoolean("ReadDebugDisabled"), "Disabled", "Enabled"); // The phone reports whether debugging is disabled
                LogFile.Log("Debugging: " + Debugging);
                Shk = FlagText(CurrentModel.ExecuteJsonMethodAsSingleBoolean("ReadSHKEnabled"), "Enabled", "Disabled");
                LogFile.Log("SHK: " + Shk);
                RdcCertificate = FlagText(CurrentModel.ExecuteJsonMethodAsSingleBoolean("ReadCertificateAvailable", new Dictionary<string, object>() { { "CertName", "RDC" } }), "Present", "Not present");
                LogFile.Log("RDC certificate: " + RdcCertificate);

                // "USB" means the phone takes its test mode image from the PC. Without it the phone boots test mode from its own storage.
                string[] BootMethods = CurrentModel.ExecuteJsonMethodAsStringList("ReadSupportedTestModeBootMethods", "BootMethod");
                TestModeBoot = BootMethods == null ? NotReported : BootMethods.Length == 0 ? "None" : string.Join(", ", BootMethods);
                LogFile.Log("Test mode boot methods: " + TestModeBoot);

                DeviceLogFiles = CurrentModel.ExecuteJsonMethodAsStringList("GetSupportedLogFiles", "SupportedLogFiles");
                LogFile.Log("Device logs: " + (DeviceLogFiles == null ? NotReported : string.Join(", ", DeviceLogFiles)));
            }
            catch (Exception ex)
            {
                // After a failed transfer the next reply cannot be trusted to belong to the next request, so stop here.
                LogFile.LogException(ex, LogType.FileOnly);
            }
        }

        private const string NotReported = "Not reported";

        private static string FlagText(bool? Flag, string TextOnTrue, string TextOnFalse)
        {
            return Flag == null ? NotReported : (bool)Flag ? TextOnTrue : TextOnFalse;
        }

        private const int DeviceLogChunkSize = 0x1000;

        private void SaveDeviceLogs(string FolderPath)
        {
            try
            {
                int Saved = 0;

                foreach (string LogName in DeviceLogFiles ?? [])
                {
                    JsonElement? SizeResult = CurrentModel.ExecuteJsonMethodAsResult("ReadLogFileSize", new Dictionary<string, object>() { { "LogFile", LogName } });
                    if (SizeResult == null || !SizeResult.Value.TryGetProperty("LogSize", out JsonElement SizeElement))
                    {
                        LogFile.Log("Device log could not be read: " + LogName, LogType.FileAndConsole);
                        continue;
                    }

                    int Size = SizeElement.GetInt32();
                    using MemoryStream Content = new();
                    bool Complete = true;

                    while (Content.Length < Size)
                    {
                        JsonElement? Chunk = CurrentModel.ExecuteJsonMethodAsResult("ReadLogFile", new Dictionary<string, object>()
                        {
                            { "LogFile", LogName },
                            { "ReadOffset", (int)Content.Length },
                            { "ReadSize", Math.Min(DeviceLogChunkSize, Size - (int)Content.Length) }
                        });

                        // The log is sent as base64 text
                        byte[] Data = Chunk != null && Chunk.Value.TryGetProperty("Log", out JsonElement LogElement) ? Convert.FromBase64String(LogElement.GetString() ?? "") : [];
                        if (Data.Length == 0)
                        {
                            Complete = false;
                            break;
                        }

                        Content.Write(Data, 0, Data.Length);
                    }

                    string FileName = string.Join("_", LogName.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
                    File.WriteAllBytes(Path.Combine(FolderPath, FileName), Content.ToArray());
                    LogFile.Log("Device log saved: " + LogName + " (" + Content.Length + " of " + Size + " bytes)", LogType.FileAndConsole);

                    if (Complete)
                    {
                        Saved++;
                    }
                }

                int Total = DeviceLogFiles?.Length ?? 0;
                DeviceLogsStatus = Saved == Total
                    ? "Saved " + Saved + " device log" + (Saved == 1 ? "" : "s") + " to " + FolderPath
                    : "Saved " + Saved + " of " + Total + " device logs to " + FolderPath + ". The others could not be read completely.";
            }
            catch (Exception ex)
            {
                LogFile.LogException(ex, LogType.FileAndConsole);
                DeviceLogsStatus = "Error: The device logs could not be saved.";
            }
        }

        public DelegateCommand SaveDeviceLogsCommand { get; } = null;

        private string[] _DeviceLogFiles = null;
        public string[] DeviceLogFiles
        {
            get
            {
                return _DeviceLogFiles;
            }
            set
            {
                _DeviceLogFiles = value;
                OnPropertyChanged(nameof(DeviceLogFiles));
                OnPropertyChanged(nameof(DeviceLogNames));
                OnPropertyChanged(nameof(HasDeviceLogs));
            }
        }

        public string DeviceLogNames => _DeviceLogFiles == null ? null : string.Join(", ", _DeviceLogFiles);

        public bool HasDeviceLogs => _DeviceLogFiles?.Length > 0;

        private string _DeviceLogsStatus = null;
        public string DeviceLogsStatus
        {
            get
            {
                return _DeviceLogsStatus;
            }
            set
            {
                _DeviceLogsStatus = value;
                OnPropertyChanged(nameof(DeviceLogsStatus));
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
                _ProductType = value;
                OnPropertyChanged(nameof(ProductType));
            }
        }

        private string _UefiSecureBoot = null;
        public string UefiSecureBoot
        {
            get
            {
                return _UefiSecureBoot;
            }
            set
            {
                _UefiSecureBoot = value;
                OnPropertyChanged(nameof(UefiSecureBoot));
            }
        }

        private string _PlatformSecureBoot = null;
        public string PlatformSecureBoot
        {
            get
            {
                return _PlatformSecureBoot;
            }
            set
            {
                _PlatformSecureBoot = value;
                OnPropertyChanged(nameof(PlatformSecureBoot));
            }
        }

        private string _SecureFfu = null;
        public string SecureFfu
        {
            get
            {
                return _SecureFfu;
            }
            set
            {
                _SecureFfu = value;
                OnPropertyChanged(nameof(SecureFfu));
            }
        }

        private string _Debugging = null;
        public string Debugging
        {
            get
            {
                return _Debugging;
            }
            set
            {
                _Debugging = value;
                OnPropertyChanged(nameof(Debugging));
            }
        }

        private string _Shk = null;
        public string Shk
        {
            get
            {
                return _Shk;
            }
            set
            {
                _Shk = value;
                OnPropertyChanged(nameof(Shk));
            }
        }

        private string _RdcCertificate = null;
        public string RdcCertificate
        {
            get
            {
                return _RdcCertificate;
            }
            set
            {
                _RdcCertificate = value;
                OnPropertyChanged(nameof(RdcCertificate));
            }
        }

        private string _TestModeBoot = null;
        public string TestModeBoot
        {
            get
            {
                return _TestModeBoot;
            }
            set
            {
                _TestModeBoot = value;
                OnPropertyChanged(nameof(TestModeBoot));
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
                _ProductCode = value;
                OnPropertyChanged(nameof(ProductCode));
            }
        }

        private string _ManufacturerModelName = null;
        public string ManufacturerModelName
        {
            get
            {
                return _ManufacturerModelName;
            }
            set
            {
                _ManufacturerModelName = value;
                OnPropertyChanged(nameof(ManufacturerModelName));
            }
        }

        private string _Operator = null;
        public string Operator
        {
            get
            {
                return _Operator;
            }
            set
            {
                _Operator = value;
                OnPropertyChanged(nameof(Operator));
            }
        }

        private string _Firmware = null;
        public string Firmware
        {
            get
            {
                return _Firmware;
            }
            set
            {
                _Firmware = value;
                OnPropertyChanged(nameof(Firmware));
            }
        }

        private string _HWID = null;
        public string HWID
        {
            get
            {
                return _HWID;
            }
            set
            {
                _HWID = value;
                OnPropertyChanged(nameof(HWID));
            }
        }

        private string _IMEI = null;
        public string IMEI
        {
            get
            {
                return _IMEI;
            }
            set
            {
                _IMEI = value;
                OnPropertyChanged(nameof(IMEI));
            }
        }

        private string _BootPolicy = null;
        public string BootPolicy
        {
            get
            {
                return _BootPolicy;
            }
            set
            {
                _BootPolicy = value;
                OnPropertyChanged(nameof(BootPolicy));
            }
        }

        private string _Db = null;
        public string Db
        {
            get
            {
                return _Db;
            }
            set
            {
                _Db = value;
                OnPropertyChanged(nameof(Db));
            }
        }

        private string _Dbx = null;
        public string Dbx
        {
            get
            {
                return _Dbx;
            }
            set
            {
                _Dbx = value;
                OnPropertyChanged(nameof(Dbx));
            }
        }

        private string _Kek = null;
        public string Kek
        {
            get
            {
                return _Kek;
            }
            set
            {
                _Kek = value;
                OnPropertyChanged(nameof(Kek));
            }
        }

        private string _Pk = null;
        public string Pk
        {
            get
            {
                return _Pk;
            }
            set
            {
                _Pk = value;
                OnPropertyChanged(nameof(Pk));
            }
        }

        private byte[] _PublicID = null;
        public byte[] PublicID
        {
            get
            {
                return _PublicID;
            }
            set
            {
                _PublicID = value;
                OnPropertyChanged(nameof(PublicID));
            }
        }

        private byte[] _WlanMac1 = null;
        public byte[] WlanMac1
        {
            get
            {
                return _WlanMac1;
            }
            set
            {
                _WlanMac1 = value;
                OnPropertyChanged(nameof(WlanMac1));
            }
        }

        private byte[] _WlanMac2 = null;
        public byte[] WlanMac2
        {
            get
            {
                return _WlanMac2;
            }
            set
            {
                _WlanMac2 = value;
                OnPropertyChanged(nameof(WlanMac2));
            }
        }

        private byte[] _WlanMac3 = null;
        public byte[] WlanMac3
        {
            get
            {
                return _WlanMac3;
            }
            set
            {
                _WlanMac3 = value;
                OnPropertyChanged(nameof(WlanMac3));
            }
        }

        private byte[] _WlanMac4 = null;
        public byte[] WlanMac4
        {
            get
            {
                return _WlanMac4;
            }
            set
            {
                _WlanMac4 = value;
                OnPropertyChanged(nameof(WlanMac4));
            }
        }

        private byte[] _BluetoothMac = null;
        public byte[] BluetoothMac
        {
            get
            {
                return _BluetoothMac;
            }
            set
            {
                _BluetoothMac = value;
                OnPropertyChanged(nameof(BluetoothMac));
            }
        }

        private bool? _IsBootloaderSecurityEnabled = null;
        public bool? IsBootloaderSecurityEnabled
        {
            get
            {
                return _IsBootloaderSecurityEnabled;
            }
            set
            {
                _IsBootloaderSecurityEnabled = value;
                OnPropertyChanged(nameof(IsBootloaderSecurityEnabled));
            }
        }

        private bool? _IsSimLocked = null;
        public bool? IsSimLocked
        {
            get
            {
                return _IsSimLocked;
            }
            set
            {
                _IsSimLocked = value;
                OnPropertyChanged(nameof(IsSimLocked));
            }
        }

        public void RebootTo(string Mode)
        {
            switch (Mode)
            {
                case "Flash":
                    RequestModeSwitch(PhoneInterfaces.Lumia_Flash);
                    break;
                case "PhoneInfo":
                    RequestModeSwitch(PhoneInterfaces.Lumia_PhoneInfo);
                    break;
                case "BootMgr":
                    RequestModeSwitch(PhoneInterfaces.Lumia_Bootloader);
                    break;
                case "Label":
                    RequestModeSwitch(PhoneInterfaces.Lumia_Label);
                    break;
                case "MassStorage":
                    RequestModeSwitch(PhoneInterfaces.Lumia_MassStorage);
                    break;
                default:
                    return;
            }
        }
    }
}
