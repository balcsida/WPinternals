import { env, exports } from "cloudflare:workers";
import { beforeEach, describe, expect, it } from "vite-plus/test";
import { isValidProfile, validate } from "../src/index.ts";

// Fill 0x40000, header 0x60000, image header in the gap, async buffers on the phone
const Profile = profileString(0x40000, 0x60000, 3);
const OtherProfile = profileString(0x60000, 0x80000, 3);

function profileString(fill: number, header: number, flags: number): string {
	const bytes = new Uint8Array(10);
	const view = new DataView(bytes.buffer);
	bytes[0] = 1;
	view.setUint32(1, fill, true);
	view.setUint32(5, header, true);
	bytes[9] = flags;
	return btoa(String.fromCharCode(...bytes));
}

function report(overrides: Record<string, unknown> = {}) {
	return {
		installId: crypto.randomUUID(),
		appVersion: "3.1.0.0",
		type: "RM-1045",
		platformId: "Nokia.MSM8974.P6180.2.2",
		phoneFirmware: "02540.00019.14522.26000",
		ffuFirmware: "02540.00019.14522.26000",
		profile: Profile,
		origin: "scan",
		outcome: "success",
		chunksDone: 257,
		chunksTotal: 257,
		...overrides,
	};
}

let address = 0;
async function send(body: unknown, ip?: string): Promise<Response> {
	return exports.default.fetch("https://example.com/v1/reports", {
		method: "POST",
		headers: { "content-type": "application/json", "cf-connecting-ip": ip ?? `10.0.${++address}.1` },
		body: JSON.stringify(body),
	});
}

async function lookup(): Promise<{ profiles: Array<Record<string, unknown>> }> {
	const r = report();
	const response = await exports.default.fetch(
		`https://example.com/v1/profiles?platform=${r.platformId}&phoneFirmware=${r.phoneFirmware}&ffuFirmware=${r.ffuFirmware}`,
		{ headers: { "cf-connecting-ip": "192.0.2.1" } },
	);
	expect(response.status).toBe(200);
	return response.json();
}

beforeEach(async () => {
	await env.DB.prepare("DELETE FROM reports").run();
});

describe("profile format", () => {
	it("takes the format the app writes", () => {
		expect(isValidProfile(Profile)).toBe(true);
	});

	it("refuses values the app would refuse", () => {
		expect(isValidProfile(profileString(0x60000, 0x40000, 3))).toBe(false); // header not above fill
		expect(isValidProfile(profileString(0x40000, 0x40000 + 0x100001, 3))).toBe(false); // header surplus too big
		expect(isValidProfile(profileString(0x4000001, 0x4000002, 3))).toBe(false); // fill too big
		expect(isValidProfile(profileString(0x40000, 0x60000, 4))).toBe(false); // unknown flag
		expect(isValidProfile("not a profile")).toBe(false);
	});
});

describe("reports", () => {
	it("stores a valid report", async () => {
		expect((await send(report())).status).toBe(204);
		const row = await env.DB.prepare("SELECT * FROM reports").first<Record<string, unknown>>();
		expect(row?.platform_id).toBe("Nokia.MSM8974.P6180.2.2");
		expect(String(row?.source_hash)).toMatch(/^[0-9a-f]{32}$/);
		expect(JSON.stringify(row)).not.toContain("10.0.");
	});

	it("refuses bad fields", async () => {
		for (const bad of [
			{ installId: "x" },
			{ platformId: "a b; DROP TABLE reports" },
			{ profile: profileString(0x60000, 0x40000, 3) },
			{ outcome: "maybe" },
			{ chunksDone: 10, chunksTotal: 5 },
			{ chunksDone: 1.5 },
		]) {
			expect(typeof validate(report(bad))).toBe("string");
			expect((await send(report(bad))).status).toBe(400);
		}
		expect((await send("[]")).status).toBe(400);
	});

	it("does not take a product code", async () => {
		const r = validate(report({ productCode: "059X8B9" }));
		expect(JSON.stringify(r)).not.toContain("059X8B9");
	});

	it("caps reports per network per day", async () => {
		for (let i = 0; i < 50; i++) {
			await env.DB.prepare(
				"INSERT INTO reports (install_id, source_hash, app_version, phone_type, platform_id, phone_firmware, ffu_firmware, profile, origin, outcome, chunks_done, chunks_total) SELECT install_id, source_hash, app_version, phone_type, platform_id, phone_firmware, ffu_firmware, profile, origin, outcome, chunks_done, chunks_total FROM reports LIMIT 1",
			).run();
			if (i === 0) {
				expect((await send(report(), "198.51.100.7")).status).toBe(204);
			}
		}
		expect((await send(report(), "198.51.100.9")).status).toBe(429);
	});
});

describe("lookup", () => {
	it("needs the phone to look up", async () => {
		const response = await exports.default.fetch("https://example.com/v1/profiles?platform=x");
		expect(response.status).toBe(400);
	});

	it("does not confirm one install", async () => {
		await send(report());
		const { profiles } = await lookup();
		expect(profiles).toHaveLength(1);
		expect(profiles[0]).toMatchObject({ profile: Profile, installs: 1, confirmed: false });
	});

	it("does not confirm many installs from one network", async () => {
		await send(report(), "203.0.113.1");
		await send(report(), "203.0.113.2");
		await send(report(), "203.0.113.3");
		const { profiles } = await lookup();
		expect(profiles[0]).toMatchObject({ installs: 3, networks: 1, confirmed: false });
	});

	it("confirms two installs on two networks", async () => {
		await send(report({ chunksDone: 20, chunksTotal: 20 }));
		await send(report());
		const { profiles } = await lookup();
		expect(profiles[0]).toMatchObject({ installs: 2, networks: 2, maxChunks: 257, confirmed: true });
	});

	it("drops a profile that fails as often as it works", async () => {
		await send(report({ profile: OtherProfile }));
		await send(report({ profile: OtherProfile, outcome: "failed", chunksDone: 30 }));
		await send(report());
		const { profiles } = await lookup();
		expect(profiles.map((p) => p.profile)).toEqual([Profile]);
	});

	it("puts confirmed profiles first", async () => {
		await send(report({ profile: OtherProfile }));
		await send(report());
		await send(report());
		const { profiles } = await lookup();
		expect(profiles.map((p) => p.profile)).toEqual([Profile, OtherProfile]);
	});
});
