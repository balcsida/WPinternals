import { bindings, defineConfig } from "cf/config";
import * as entrypoint from "./src/index.ts" with { type: "cf-worker" };

export default defineConfig({
	worker: {
		name: "wpinternals-flash-profiles",
		compatibilityDate: "2026-12-08",
		entrypoint,
		observability: { enabled: true },
		env: {
			DB: bindings.d1({ name: "wpinternals-flash-profiles", id: "3ab11a0e-075b-4410-9048-9f5f6b57246f" }),
			// Keys the hash of the network a report came from. Set with `cf workers secrets update`.
			SOURCE_KEY: bindings.secret(),
			REPORT_LIMIT: bindings.rateLimit({ namespace: "4101", simple: { limit: 10, period: 60 } }),
			LOOKUP_LIMIT: bindings.rateLimit({ namespace: "4102", simple: { limit: 60, period: 60 } }),
		},
	},
});
