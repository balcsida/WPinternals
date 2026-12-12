# Windows Phone Internals

Windows Phone Internals (WPinternals or WPI for short) is a tool designed to unlock the bootloader and/or secure boot of select Lumia devices made by Nokia and Microsoft.
Thanks to specifically crafted exploits/techniques the tool is able to disable Bootloader Security/SecureBoot on select Lumia models.

After unlocking your bootloader you will be able to notably perform the following actions:

- Boot other Operating Systems
- Enable Root Access (on select OS versions)
- Flash Custom ROMs
- Backup your current Windows Phone ROM
- Access your phone internal storage over USB

## Root Access

Root Access is a set of patches/hacks disabling security inside Windows Phone at its root. Kernel Security, Permission checks, application container security, deployment capability security and much gets disabled as part of enabling root access.

## Shared flashing profiles

To unlock a phone, the custom flash needs settings that fit the phone's firmware: its flashing profile. Without one the tool scans for them, and every try restarts the phone. Profiles for the Lumia 930, 640 and 950 come with the tool.

Since 3.1 Preview 2 you can also share the profiles that worked on your phone, so the next person with the same firmware can skip the scan:

- Before a custom flash, if there is no profile on your PC and none built in, the tool asks the [shared profiles service](FlashProfileService) for one that worked on the same phone firmware with the same FFU firmware. It gets one try, and if it doesn't work the tool scans as before.
- A shared profile counts as confirmed once it worked on 2 or more PCs on different networks. It's dropped when it fails as often as it works.
- Sharing your own results is opt-in. The tool asks once before the first custom flash, and you can change it on the Download page. A report holds the phone type, platform ID, firmware versions, the flashing settings, whether the flash got through and a random install ID. No serial number, IMEI, product code or IP address is stored.

You can also move profiles between PCs with "Export flashing profiles..." and "Import flashing profiles..." on the Download page.

## How to get started?

The tool contains all the documentation you need to know more about the tool, we invite you to read the getting started section of the tool to know more.

## Where do I download the tool?

Here: https://github.com/balcsida/WPinternals/releases

This is a fork of [ReneLergner/WPinternals](https://github.com/ReneLergner/WPinternals), with downloads from LumiaDB and shared flashing profiles. The original releases are here: https://github.com/ReneLergner/WPinternals/releases
