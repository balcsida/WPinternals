import { env } from "cloudflare:workers";

// Shared flashing profiles for Windows Phone Internals.
//
// A flashing profile holds the settings with which the custom flash gets through on a phone. Without one the app scans
// for them, and every try restarts the phone. Installs that agreed to share send a report after each custom flash, and
// before a flash the app asks here for profiles that worked for the same phone firmware and FFU firmware.
//
// GET  /v1/profiles?platform=<PlatformID>&phoneFirmware=<version>&ffuFirmware=<version>
// POST /v1/reports

// A profile is handed out as confirmed when this many different installs, from this many different networks,
// reported it working, and fewer installs reported it failing.
export const MinimumConfirmations = 2;

// Same limits as FlashProfileStore.IsValid in the app
const MaximumFillSize = 0x4000000;
const MaximumHeaderSurplus = 0x100000;

const Origins = ["scan", "saved", "builtin", "shared"] as const;
const Outcomes = ["success", "failed"] as const;

const InstallIdPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const PlatformIdPattern = /^[A-Za-z0-9._-]{3,64}$/;
const FirmwarePattern = /^[A-Za-z0-9._-]{1,40}$/;
const PhoneTypePattern = /^[A-Za-z0-9._-]{0,24}$/;
const AppVersionPattern = /^[0-9A-Za-z.+-]{1,32}$/;
const MaximumChunks = 10_000_000;
const MaximumBodyBytes = 4096;
// A whole bootloader unlock is a handful of custom flashes. Anything far above that is not one person with a phone.
const MaximumReportsPerNetworkPerDay = 50;

export interface Report {
	installId: string;
	appVersion: string;
	type: string;
	platformId: string;
	phoneFirmware: string;
	ffuFirmware: string;
	profile: string;
	origin: (typeof Origins)[number];
	outcome: (typeof Outcomes)[number];
	chunksDone: number;
	chunksTotal: number;
}

export interface SharedProfile {
	profile: string;
	installs: number;
	networks: number;
	failures: number;
	maxChunks: number;
	confirmed: boolean;
}

export default {
	async fetch(request: Request): Promise<Response> {
		const url = new URL(request.url);

		if (url.pathname === "/") {
			return new Response(
				"Shared flashing profiles for Windows Phone Internals: https://github.com/balcsida/WPinternals\n",
				{ headers: { "content-type": "text/plain; charset=utf-8" } },
			);
		}

		if (url.pathname === "/v1/profiles") {
			if (request.method !== "GET") {
				return error(405, "Use GET");
			}
			if (!(await env.LOOKUP_LIMIT.limit({ key: await sourceHash(request) })).success) {
				return error(429, "Too many requests");
			}
			return lookup(url.searchParams);
		}

		if (url.pathname === "/v1/reports") {
			if (request.method !== "POST") {
				return error(405, "Use POST");
			}
			const source = await sourceHash(request);
			if (!(await env.REPORT_LIMIT.limit({ key: source })).success) {
				return error(429, "Too many requests");
			}
			return receive(request, source);
		}

		return error(404, "Not found");
	},
} satisfies ExportedHandler;

async function lookup(params: URLSearchParams): Promise<Response> {
	const platformId = params.get("platform") ?? "";
	const phoneFirmware = params.get("phoneFirmware") ?? "";
	const ffuFirmware = params.get("ffuFirmware") ?? "";
	if (!PlatformIdPattern.test(platformId) || !FirmwarePattern.test(phoneFirmware) || !FirmwarePattern.test(ffuFirmware)) {
		return error(400, "platform, phoneFirmware and ffuFirmware are required");
	}

	const { results } = await env.DB.prepare(
		`SELECT profile,
			COUNT(DISTINCT CASE WHEN outcome = 'success' THEN install_id END) AS installs,
			COUNT(DISTINCT CASE WHEN outcome = 'success' THEN source_hash END) AS networks,
			COUNT(DISTINCT CASE WHEN outcome = 'failed' THEN install_id END) AS failures,
			COALESCE(MAX(CASE WHEN outcome = 'success' THEN chunks_done END), 0) AS maxChunks
		FROM reports
		WHERE platform_id = ?1 AND phone_firmware = ?2 AND ffu_firmware = ?3
		GROUP BY profile`,
	)
		.bind(platformId, phoneFirmware, ffuFirmware)
		.all<Omit<SharedProfile, "confirmed">>();

	const profiles: SharedProfile[] = results
		.map((p) => ({
			...p,
			confirmed: p.installs >= MinimumConfirmations && p.networks >= MinimumConfirmations && p.failures < p.installs,
		}))
		.filter((p) => p.installs > p.failures)
		.sort(
			(a, b) =>
				Number(b.confirmed) - Number(a.confirmed) ||
				b.installs - b.failures - (a.installs - a.failures) ||
				b.maxChunks - a.maxChunks,
		);

	return Response.json({ profiles }, { headers: { "cache-control": "no-store" } });
}

async function receive(request: Request, source: string): Promise<Response> {
	const body = await request.text();
	if (body.length > MaximumBodyBytes) {
		return error(413, "Report is too large");
	}

	let parsed: unknown;
	try {
		parsed = JSON.parse(body);
	} catch {
		return error(400, "Report is not JSON");
	}

	const report = validate(parsed);
	if (typeof report === "string") {
		return error(400, report);
	}

	const today = await env.DB.prepare(
		"SELECT COUNT(*) AS count FROM reports WHERE source_hash = ?1 AND received_at > strftime('%Y-%m-%dT%H:%M:%SZ', 'now', '-1 day')",
	)
		.bind(source)
		.first<{ count: number }>();
	if ((today?.count ?? 0) >= MaximumReportsPerNetworkPerDay) {
		return error(429, "Too many reports from this network today");
	}

	await env.DB.prepare(
		`INSERT INTO reports (install_id, source_hash, app_version, phone_type, platform_id, phone_firmware, ffu_firmware,
			profile, origin, outcome, chunks_done, chunks_total)
		VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12)`,
	)
		.bind(
			report.installId.toLowerCase(),
			source,
			report.appVersion,
			report.type,
			report.platformId,
			report.phoneFirmware,
			report.ffuFirmware,
			report.profile,
			report.origin,
			report.outcome,
			report.chunksDone,
			report.chunksTotal,
		)
		.run();

	return new Response(null, { status: 204 });
}

// Returns the report, or why it was refused
export function validate(input: unknown): Report | string {
	if (typeof input !== "object" || input === null || Array.isArray(input)) {
		return "Report must be a JSON object";
	}
	const r = input as Record<string, unknown>;

	const text = (name: string, pattern: RegExp): string | undefined => {
		const value = r[name];
		return typeof value === "string" && pattern.test(value) ? value : undefined;
	};

	const installId = text("installId", InstallIdPattern);
	if (installId === undefined) return "installId must be a UUID";
	const appVersion = text("appVersion", AppVersionPattern);
	if (appVersion === undefined) return "appVersion is not valid";
	const type = text("type", PhoneTypePattern);
	if (type === undefined) return "type is not valid";
	const platformId = text("platformId", PlatformIdPattern);
	if (platformId === undefined) return "platformId is not valid";
	const phoneFirmware = text("phoneFirmware", FirmwarePattern);
	if (phoneFirmware === undefined) return "phoneFirmware is not valid";
	const ffuFirmware = text("ffuFirmware", FirmwarePattern);
	if (ffuFirmware === undefined) return "ffuFirmware is not valid";

	const profile = r.profile;
	if (typeof profile !== "string" || !isValidProfile(profile)) return "profile is not a valid flashing profile";

	const origin = r.origin;
	if (!Origins.includes(origin as Report["origin"])) return "origin is not valid";
	const outcome = r.outcome;
	if (!Outcomes.includes(outcome as Report["outcome"])) return "outcome is not valid";

	const chunksDone = r.chunksDone;
	const chunksTotal = r.chunksTotal;
	if (!Number.isInteger(chunksDone) || !Number.isInteger(chunksTotal)) return "chunksDone and chunksTotal must be integers";
	if ((chunksDone as number) < 0 || (chunksTotal as number) < (chunksDone as number) || (chunksTotal as number) > MaximumChunks) {
		return "chunksDone and chunksTotal are out of range";
	}

	return {
		installId,
		appVersion,
		type,
		platformId,
		phoneFirmware,
		ffuFirmware,
		profile,
		origin: origin as Report["origin"],
		outcome: outcome as Report["outcome"],
		chunksDone: chunksDone as number,
		chunksTotal: chunksTotal as number,
	};
}

// The format of FlashProfile.ProfileAsString in the app: version 1, fill size, header size, flags
export function isValidProfile(profile: string): boolean {
	if (!/^[A-Za-z0-9+/]{14}==$/.test(profile)) {
		return false;
	}
	const bytes = Uint8Array.from(atob(profile), (c) => c.charCodeAt(0));
	if (bytes.length !== 10 || bytes[0] !== 1 || (bytes[9] & ~3) !== 0) {
		return false;
	}
	const view = new DataView(bytes.buffer);
	const fillSize = view.getUint32(1, true);
	const headerSize = view.getUint32(5, true);
	return fillSize <= MaximumFillSize && headerSize > fillSize && headerSize - fillSize <= MaximumHeaderSurplus;
}

// A keyed hash of the network the request came from. The address itself is never stored.
async function sourceHash(request: Request): Promise<string> {
	const address = request.headers.get("cf-connecting-ip") ?? "unknown";
	const network = address.includes(":")
		? address.split(":").slice(0, 3).join(":") + "::/48"
		: address.split(".").slice(0, 3).join(".") + ".0/24";
	const key = await crypto.subtle.importKey(
		"raw",
		new TextEncoder().encode(env.SOURCE_KEY),
		{ name: "HMAC", hash: "SHA-256" },
		false,
		["sign"],
	);
	const signature = await crypto.subtle.sign("HMAC", key, new TextEncoder().encode(network));
	return [...new Uint8Array(signature).slice(0, 16)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

function error(status: number, message: string): Response {
	return Response.json({ error: message }, { status });
}
