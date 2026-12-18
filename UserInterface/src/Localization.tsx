import React, {createContext, useContext, useEffect, useRef, useState} from "react";
import {Native} from "./Native";

/** The string table the backend returned for one locale, plus every locale it knows. */
export interface I18nPayload {
    locale: string;
    strings: Record<string, string>;
    available: string[];
}

/**
 * Filled in by each app's generated key file through module augmentation:
 *
 * ```ts
 * declare module "@t2penbix99wcoxkv3a4g/photino-net-utils" {
 *     interface LocalizationKeys {
 *         "tray.open": true;
 *     }
 * }
 * ```
 *
 * An app that has no generated file leaves it empty and every string is accepted.
 */
export interface LocalizationKeys {
}

/** Every key the app ships, or `string` until the generated file augments the interface. */
export type LocalizationKey = keyof LocalizationKeys extends never ? string : keyof LocalizationKeys;

/** The translator; the key type comes from the augmented {@link LocalizationKeys}. */
export type Translate<TKey extends string = LocalizationKey> = (
    key: TKey,
    params?: Record<string, string | number>
) => string;

/** Falls back to the key itself so a missing translation is obvious but never breaks the UI. */
export function createTranslator<TKey extends string = LocalizationKey>(
    strings: Record<string, string>
): Translate<TKey> {
    // Keys are case-insensitive, exactly like PhotinoNetUtils.Localization: a translation file may
    // not declare the same key twice, and the backend keeps the first spelling when it does. A
    // lower-cased lookup table reproduces that rule without touching the payload.
    const lookup = new Map<string, string>();
    for (const [key, value] of Object.entries(strings)) {
        const normalized = key.toLowerCase();
        if (!lookup.has(normalized)) lookup.set(normalized, value);
    }

    return (key, params) => {
        const template = lookup.get(key.toLowerCase()) ?? key;
        if (!params) return template;

        return template.replace(/\{(\w+)}/g, (match, name: string) =>
            name in params ? String(params[name]) : match
        );
    };
}

/** Loads the string table for the current (or a specific) language from the backend. */
export async function loadStrings(locale?: string): Promise<I18nPayload> {
    if (!Native.available) return {locale: "en", strings: {}, available: ["en"]};

    return await Native.request<I18nPayload>("i18n.get", locale ? {locale} : undefined);
}

export const TranslationContext = createContext<Translate>(createTranslator({}));

/** BCP-47 tag of the language the backend resolved, for locale-aware formatting. */
export const LocaleContext = createContext<string>("en");

export function useTranslation<TKey extends string = LocalizationKey>(): Translate<TKey> {
    return useContext(TranslationContext) as Translate<TKey>;
}

export function useLocale(): string {
    return useContext(LocaleContext);
}

function sameStrings(left: Record<string, string>, right: Record<string, string>): boolean {
    const keys = Object.keys(left);

    if (keys.length !== Object.keys(right).length) return false;

    for (const key of keys)
        if (!Object.prototype.hasOwnProperty.call(right, key) || left[key] !== right[key]) return false;

    return true;
}

/** Reads the app's language setting from a `settings.changed` payload when it has a known name. */
function settingsLanguage(data: unknown): string | undefined {
    if (typeof data !== "object" || data === null) return undefined;

    const record = data as Record<string, unknown>;

    for (const key of Object.keys(record)) {
        const name = key.toLowerCase();
        if ((name === "language" || name === "locale" || name === "lang" || name === "uilanguage") &&
            typeof record[key] === "string")
            return record[key];
    }

    return undefined;
}

/** Loads the string table from the backend and reloads it when the language setting changes. */
export const LocalizationProvider: React.FC<{children: React.ReactNode}> = ({children}) => {
    const [translate, setTranslate] = useState<Translate>(() => createTranslator({}));
    const [locale, setLocale] = useState("en");
    const stringsRef = useRef<Record<string, string>>({});
    const languageRef = useRef<string | undefined>(undefined);

    useEffect(() => {
        let cancelled = false;
        let latest = 0;

        const load = async () => {
            const request = ++latest;

            try {
                const payload = await loadStrings();
                if (cancelled || request !== latest) return;

                if (!sameStrings(stringsRef.current, payload.strings)) {
                    stringsRef.current = payload.strings;
                    const next = createTranslator(payload.strings);
                    setTranslate(() => next);
                }

                setLocale(payload.locale);
                languageRef.current ??= payload.locale;
            } catch {
                // Keep the key-fallback translator.
            }
        };

        void load();

        const unsubscribe = Native.on("settings.changed", (message) => {
            const language = settingsLanguage(message.data);

            // An app whose settings payload has no language-like field still reloads, as before.
            if (language !== undefined) {
                if (language === languageRef.current) return;
                languageRef.current = language;
            }

            void load();
        });

        return () => {
            cancelled = true;
            unsubscribe();
        };
    }, []);

    /* Chromium picks the CJK fallback font from this, so it has to follow the UI language. */
    useEffect(() => {
        document.documentElement.lang = locale;
    }, [locale]);

    return (
        <TranslationContext.Provider value={translate}>
            <LocaleContext.Provider value={locale}>{children}</LocaleContext.Provider>
        </TranslationContext.Provider>
    );
};
