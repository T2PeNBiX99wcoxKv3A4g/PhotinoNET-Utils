import {writeLog} from "./Log";

export interface NativeMessage {
    id?: unknown;
    type?: string;
    ok?: unknown;
    error?: unknown;
    data?: unknown;

    [key: string]: unknown;
}

declare global {
    interface External {
        sendMessage(message: string): void;

        receiveMessage(callback: (message: string) => void): void;
    }
}

type NativeMessageHandler = (message: NativeMessage) => void;

interface PendingRequest {
    resolve: (value: unknown) => void;
    reject: (reason: Error) => void;
    timeoutId: ReturnType<typeof setTimeout>;
}

const DEFAULT_TIMEOUT_MS = 15_000;

/**
 * True when the page is served by the app's own scheme rather than the dev server. Every desktop
 * shell uses a scheme of its own (yafm, urlcheck, …), so the test is on the protocol family.
 */
function isAppScheme(protocol: string): boolean {
    return protocol !== "" && protocol !== "http:" && protocol !== "https:" && protocol !== "file:";
}

/** The origin the page was served from when it is one of the app's own schemes, else "". */
export const schemeOrigin = typeof location !== "undefined" && isAppScheme(location.protocol)
    ? location.origin
    : "";

const RPC_PATH = "/rpc/";

const handlers = new Set<NativeMessageHandler>();
const pendingRequests = new Map<string, PendingRequest>();

let initialized = false;
let requestSequence = 0;
let heartbeatTimer: ReturnType<typeof setInterval> | undefined;

function hasBridge(): boolean {
    return typeof window !== "undefined" && typeof window.external?.sendMessage === "function";
}

/** True when the page is served from the app's scheme, so calls travel as requests to it. */
function hasScheme(): boolean {
    return schemeOrigin !== "";
}

/**
 * Registers the single `receiveMessage` callback used for every message coming from C#.
 * Photino's bridge adds a listener each time it is called, so this must run exactly once.
 */
function ensureInitialized(): void {
    if (initialized) return;
    initialized = true;

    if (typeof window === "undefined" || typeof window.external?.receiveMessage !== "function") {
        return;
    }

    window.external.receiveMessage((rawMessage) => handleIncoming(rawMessage));
}

function handleIncoming(rawMessage: string): void {
    let message: NativeMessage;
    try {
        message = JSON.parse(rawMessage);
    } catch (error) {
        writeLog("warn", "Received a non-JSON message", {rawMessage, error}, "native");
        return;
    }

    // Resolve a pending request/response pair when the reply carries a matching id.
    const id = typeof message.id === "string" ? message.id : undefined;
    const pending = id ? pendingRequests.get(id) : undefined;
    if (id && pending) {
        pendingRequests.delete(id);
        clearTimeout(pending.timeoutId);

        if (message.ok === false) {
            pending.reject(new Error(typeof message.error === "string" ? message.error : "Native request failed."));
        } else {
            pending.resolve(message.data);
        }
    }

    // Always forward the raw message to any subscribed listeners (events have no id).
    handlers.forEach((handler) => {
        try {
            handler(message);
        } catch (error) {
            writeLog("error", "Message handler threw", {error}, "native");
        }
    });
}

function startHeartbeat(): void {
    if (heartbeatTimer !== undefined) return;

    const beat = () => {
        if (!hasBridge()) return;

        const root = document.getElementById("root");
        const blank = root !== null && root.childElementCount === 0;
        window.external.sendMessage(JSON.stringify({type: "webview.heartbeat", payload: {blank}}));
    };

    beat();
    heartbeatTimer = setInterval(beat, 5_000);
}

export const Native = {
    /** True when running inside the Photino desktop shell (false in a plain browser). */
    get available(): boolean {
        return hasBridge() || hasScheme();
    },

    /** Fire-and-forget message to C#. */
    send(message: Record<string, unknown> & { type: string }): void {
        if (hasScheme()) {
            // The answer is not read; only the fact that the host was told matters.
            void fetch(`${schemeOrigin}${RPC_PATH}${encodeURIComponent(message.type)}`, {
                method: "POST",
                headers: {"Content-Type": "application/json"},
                body: JSON.stringify(message),
                keepalive: true,
            }).catch((error) => writeLog("debug", "Dropped message", {type: message.type, error}, "native"));

            if (message.type === "app.ready") startHeartbeat();
            return;
        }

        if (!hasBridge()) {
            writeLog("debug", "Bridge unavailable, dropping message", {type: message.type}, "native");
            return;
        }

        ensureInitialized();
        window.external.sendMessage(JSON.stringify(message));
        if (message.type === "app.ready") startHeartbeat();
    },

    /** Sends a message and resolves with the C# reply's `data` field. */
    async request<T = unknown>(type: string, payload?: unknown, timeoutMs = DEFAULT_TIMEOUT_MS): Promise<T> {
        if (hasScheme()) {
            const controller = new AbortController();
            const timeoutId = setTimeout(() => controller.abort(), timeoutMs);

            try {
                const response = await fetch(`${schemeOrigin}${RPC_PATH}${encodeURIComponent(type)}`, {
                    method: "POST",
                    headers: {"Content-Type": "application/json"},
                    body: JSON.stringify({type, id: `req-${++requestSequence}-${Date.now()}`, payload}),
                    signal: controller.signal,
                });

                if (!response.ok) throw new Error(`Native request '${type}' failed (${response.status}).`);

                const message = (await response.json()) as NativeMessage;

                if (message.ok === false) {
                    throw new Error(typeof message.error === "string" ? message.error : "Native request failed.");
                }

                return message.data as T;
            } catch (error) {
                if (error instanceof Error && error.name === "AbortError") {
                    throw new Error(`Native request '${type}' timed out after ${timeoutMs}ms.`);
                }

                throw error;
            } finally {
                clearTimeout(timeoutId);
            }
        }

        if (!hasBridge()) {
            return Promise.reject(new Error("Native bridge is not available."));
        }

        ensureInitialized();

        const id = `req-${++requestSequence}-${Date.now()}`;
        return new Promise<T>((resolve, reject) => {
            const timeoutId = setTimeout(() => {
                pendingRequests.delete(id);
                reject(new Error(`Native request '${type}' timed out after ${timeoutMs}ms.`));
            }, timeoutMs);

            pendingRequests.set(id, {resolve: resolve as (value: unknown) => void, reject, timeoutId});
            window.external.sendMessage(JSON.stringify({type, id, payload}));
        });
    },

    /** Subscribes to every message from C# (replies and unsolicited events). Returns an unsubscribe fn. */
    on(handler: NativeMessageHandler): () => void {
        ensureInitialized();
        handlers.add(handler);
        return () => handlers.delete(handler);
    },
};
