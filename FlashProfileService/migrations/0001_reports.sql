-- One row per custom flash that a WPinternals install chose to share.
-- No IP address, serial number, IMEI or product code is stored. source_hash is a keyed hash of the network
-- the report came from (/24 for IPv4, /48 for IPv6), only used to count how many different networks
-- confirmed a profile.
CREATE TABLE reports (
	id INTEGER PRIMARY KEY AUTOINCREMENT,
	received_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%SZ', 'now')),
	install_id TEXT NOT NULL,
	source_hash TEXT NOT NULL,
	app_version TEXT NOT NULL,
	phone_type TEXT NOT NULL,
	platform_id TEXT NOT NULL COLLATE NOCASE,
	phone_firmware TEXT NOT NULL COLLATE NOCASE,
	ffu_firmware TEXT NOT NULL COLLATE NOCASE,
	profile TEXT NOT NULL,
	origin TEXT NOT NULL CHECK (origin IN ('scan', 'saved', 'builtin', 'shared')),
	outcome TEXT NOT NULL CHECK (outcome IN ('success', 'failed')),
	chunks_done INTEGER NOT NULL CHECK (chunks_done >= 0),
	chunks_total INTEGER NOT NULL CHECK (chunks_total >= chunks_done)
);

CREATE INDEX reports_by_phone ON reports (platform_id, phone_firmware, ffu_firmware);
CREATE INDEX reports_by_source ON reports (source_hash, received_at);
