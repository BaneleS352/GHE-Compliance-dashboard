/**
 * Development endpoint diagnostics: compare the Vite `/api` proxy target with
 * the URL the ASP.NET backend is actually listening on. A mismatch produces
 * `ECONNREFUSED` at the proxy, which looks like a backend crash; the message
 * here names the reachability problem instead.
 */
export interface DevEndpointDiagnostic {
  ok: boolean;
  message: string;
}

function normalizeOrigin(value: string): string | null {
  try {
    const url = new URL(value.trim());
    return `${url.protocol}//${url.host}`.toLowerCase();
  } catch {
    return null;
  }
}

export function diagnoseApiProxy(proxyTarget: string, backendUrl?: string): DevEndpointDiagnostic {
  const target = normalizeOrigin(proxyTarget);
  if (!target) {
    return { ok: false, message: `The Vite /api proxy target "${proxyTarget}" is not a valid URL.` };
  }

  if (!backendUrl || !backendUrl.trim()) {
    return {
      ok: true,
      message: `Vite /api proxy -> ${target} (set GHE_BACKEND_URL to compare it with the backend).`,
    };
  }

  const backend = normalizeOrigin(backendUrl);
  if (!backend) {
    return { ok: false, message: `GHE_BACKEND_URL "${backendUrl}" is not a valid URL.` };
  }

  if (target === backend) {
    return {
      ok: true,
      message: `Vite /api proxy -> ${target} matches GHE_BACKEND_URL configuration; this does not verify that the backend is listening.`,
    };
  }

  const targetPort = new URL(target).port || "80";
  return {
    ok: false,
    message:
      `Port mismatch: the Vite /api proxy forwards to ${target} but the ASP.NET backend listens on ${backend}. ` +
      `Requests would fail with ECONNREFUSED - this is reachability, not a missing log. ` +
      `Start the backend on port ${targetPort} or set E2E_API_URL=${backend}.`,
  };
}
