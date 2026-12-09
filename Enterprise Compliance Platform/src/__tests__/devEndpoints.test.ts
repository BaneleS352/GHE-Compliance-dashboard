import { describe, expect, it } from "vitest";
import { diagnoseApiProxy } from "@/config/devEndpoints";

describe("development API proxy diagnostics", () => {
  it("accepts a matching proxy target and backend URL", () => {
    const result = diagnoseApiProxy("http://localhost:3001", "http://localhost:3001/");
    expect(result.ok).toBe(true);
    expect(result.message).toContain("matches GHE_BACKEND_URL configuration");
    expect(result.message).toContain("does not verify that the backend is listening");
  });

  it("names a port mismatch as reachability, not a missing log", () => {
    const result = diagnoseApiProxy("http://localhost:3001", "http://localhost:5175");
    expect(result.ok).toBe(false);
    expect(result.message).toContain("Port mismatch");
    expect(result.message).toContain("ECONNREFUSED");
    expect(result.message).toContain("http://localhost:3001");
    expect(result.message).toContain("http://localhost:5175");
  });

  it("reports the proxy target when the backend URL is unknown", () => {
    const result = diagnoseApiProxy("http://localhost:3001");
    expect(result.ok).toBe(true);
    expect(result.message).toContain("http://localhost:3001");
  });

  it("rejects malformed URLs", () => {
    expect(diagnoseApiProxy("not-a-url").ok).toBe(false);
    expect(diagnoseApiProxy("http://localhost:3001", "not-a-url").ok).toBe(false);
  });
});
