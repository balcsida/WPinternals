import { cloudflareTest, readD1Migrations } from "@cloudflare/vitest-plugin";
import { defineConfig } from "vite-plus";

export default defineConfig(async () => ({
	plugins: [
		cloudflareTest({
			config: true,
			miniflare: {
				bindings: {
					SOURCE_KEY: "test-key",
					TEST_MIGRATIONS: await readD1Migrations("migrations"),
				},
			},
		}),
	],
	test: { setupFiles: ["./test/apply-migrations.ts"] },
}));
