# Shared flashing profiles

A Cloudflare Worker with a D1 database, so installs of WPinternals can share the flashing profiles they find and skip the scan (one phone restart per try) when someone else already found one for the same firmware.

Live at https://wpinternals-flash-profiles.balcsida.workers.dev, used by `WPinternals/Config/SharedFlashProfiles.cs`.

## How it works

- Before a custom flash, when there is no profile on the PC and none built in, the app calls `GET /v1/profiles?platform=&phoneFirmware=&ffuFirmware=` and tries the best result once. If it fails, the app scans as before.
- After a custom flash the app sends `POST /v1/reports` with the settings, the outcome and how many chunks got through. Only if the user said yes (asked once before the first custom flash, a checkbox on the Download page after that). Nothing is sent from the command line unless it was switched on in the app.
- A profile is `confirmed` when at least 2 installs from at least 2 networks reported it working, and fewer installs reported it failing. Profiles with as many failures as successes are not handed out.

What is stored per report: a random install ID, a keyed hash of the network (/24 or /48, never the address), app version, phone type, platform ID, phone and FFU firmware, the 10-byte profile, where it came from, the outcome and the chunk counts. No product code, serial number or IMEI.

## Limits

- 10 reports and 60 lookups per minute per network (rate limit bindings), 50 reports per network per day.
- 4 KB per report, every field checked against a pattern, profiles checked with the same rules as the app.

## Deploy

```sh
npm install
npm test
npx cf deploy
```

Schema changes go in `migrations/`, then:

```sh
cf d1 migrations apply 3ab11a0e-075b-4410-9048-9f5f6b57246f --dir migrations
```

`SOURCE_KEY` is a secret. Changing it (`cf workers secrets update`) makes old and new reports from the same network count as different networks.

## Cleaning up abuse

```sh
DB=3ab11a0e-075b-4410-9048-9f5f6b57246f

# Who reported a profile
cf d1 query $DB --sql "SELECT install_id, source_hash, outcome, chunks_done, received_at FROM reports WHERE platform_id = 'Nokia.MSM8974.P6180.2.2' AND profile = 'AQAABAAAAAYAAw=='"

# Busiest sources in the last week
cf d1 query $DB --sql "SELECT source_hash, COUNT(*) AS n, COUNT(DISTINCT install_id) AS installs FROM reports WHERE received_at > strftime('%Y-%m-%dT%H:%M:%SZ', 'now', '-7 days') GROUP BY source_hash ORDER BY n DESC LIMIT 20"

# Remove everything from one source or one install
cf d1 query $DB --sql "DELETE FROM reports WHERE source_hash = '<hash>'"
cf d1 query $DB --sql "DELETE FROM reports WHERE install_id = '<uuid>'"
```
