const MAX_BODY_BYTES = 524288; // 512 KB hard ceiling (decompressed JSON)
const DAILY_CAP_PER_SIGNATURE = 20;
const EXPECTED_CLIENT_HEADER = "ProjectBunnyModManager";

function jsonResponse(body, status = 200) {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      "content-type": "application/json; charset=utf-8",
      "cache-control": "no-store"
    }
  });
}

function sanitizeSegment(raw, fallback = "unknown", maxLen = 80) {
  if (typeof raw !== "string") return fallback;
  const cleaned = raw.trim().replace(/[^A-Za-z0-9._+-]+/g, "_").replace(/^_+|_+$/g, "");
  return cleaned.length > 0 ? cleaned.slice(0, maxLen) : fallback;
}

async function readRequestBytes(request) {
  const contentLength = Number(request.headers.get("content-length") || "0");
  if (contentLength > MAX_BODY_BYTES) {
    return { error: "payload_too_large" };
  }

  let stream = request.body;
  if (!stream) return { error: "empty_body" };

  const encoding = (request.headers.get("content-encoding") || "").toLowerCase();
  if (encoding === "gzip") {
    stream = stream.pipeThrough(new DecompressionStream("gzip"));
  }

  const reader = stream.getReader();
  const chunks = [];
  let total = 0;
  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > MAX_BODY_BYTES) {
      await reader.cancel();
      return { error: "payload_too_large" };
    }
    chunks.push(value);
  }

  const merged = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    merged.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return { bytes: merged };
}

export default {
  async fetch(request, env, ctx) {
    const url = new URL(request.url);

    if (request.method === "GET" && (url.pathname === "/health" || url.pathname === "/")) {
      return jsonResponse({ ok: true, service: "projectbunny-crash-worker" });
    }

    if (request.method !== "POST" || url.pathname !== "/v1/report") {
      return jsonResponse({ ok: false, error: "not_found" }, 404);
    }

    if (request.headers.get("x-pb-client") !== EXPECTED_CLIENT_HEADER) {
      return jsonResponse({ ok: false, error: "forbidden" }, 403);
    }

    const readResult = await readRequestBytes(request);
    if (readResult.error === "payload_too_large") {
      return jsonResponse({ ok: false, error: "payload_too_large", maxBytes: MAX_BODY_BYTES }, 413);
    }
    if (readResult.error || !readResult.bytes) {
      return jsonResponse({ ok: false, error: readResult.error || "invalid_body" }, 400);
    }

    let payload;
    try {
      payload = JSON.parse(new TextDecoder("utf-8").decode(readResult.bytes));
    } catch {
      return jsonResponse({ ok: false, error: "invalid_json" }, 400);
    }

    if (!payload || typeof payload !== "object" || typeof payload.crashSignature !== "string") {
      return jsonResponse({ ok: false, error: "missing_crash_signature" }, 400);
    }

    const now = new Date();
    const dateKey = now.toISOString().slice(0, 10); // YYYY-MM-DD
    const timeKey = now.toISOString().slice(11, 19).replace(/:/g, "");
    const signature = sanitizeSegment(payload.crashSignature, "unknown", 80);
    const prefix = `reports/${dateKey}/${signature}/`;

    const existing = await env.CRASH_BUCKET.list({ prefix, limit: DAILY_CAP_PER_SIGNATURE + 1 });
    if (existing.objects.length >= DAILY_CAP_PER_SIGNATURE) {
      return jsonResponse({ ok: true, deduplicated: true, signature }, 202);
    }

    const reportId = crypto.randomUUID().slice(0, 8);
    const objectKey = `${prefix}${timeKey}_${reportId}.json`;
    const record = {
      receivedAtUtc: now.toISOString(),
      reportId,
      cfCountry: request.cf?.country || null,
      ...payload
    };

    await env.CRASH_BUCKET.put(objectKey, JSON.stringify(record, null, 2), {
      httpMetadata: { contentType: "application/json; charset=utf-8" },
      customMetadata: {
        appVersion: String(payload.appVersion || "").slice(0, 32),
        faultModule: String(payload.faultModule || "").slice(0, 64),
        faultModuleVersion: String(payload.faultModuleVersion || "").slice(0, 32),
        exceptionCode: String(payload.exceptionCode || "").slice(0, 32),
        gpu: String(payload.gpuName || "").slice(0, 64),
        driverVersion: String(payload.gpus?.[0]?.driverVersion || "").slice(0, 32),
        d3d12LogStatus: String(payload.d3d12LogStatus || "").slice(0, 24)
      }
    });

    if (env.WEBHOOK_URL && existing.objects.length === 0) {
      const summary = `[ProjectBunny Crash] ${signature} | app=${payload.appVersion || "?"} | modCount=${Array.isArray(payload.activeMods) ? payload.activeMods.length : 0} | key=${objectKey}`;
      ctx.waitUntil(
        fetch(env.WEBHOOK_URL, {
          method: "POST",
          headers: { "content-type": "application/json" },
          body: JSON.stringify({ content: summary, msg_type: "text", text: { content: summary } })
        }).catch(() => {})
      );
    }

    return jsonResponse({ ok: true, id: reportId, key: objectKey, signature }, 201);
  }
};
