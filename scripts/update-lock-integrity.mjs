#!/usr/bin/env node
// Points a lockfile entry's "integrity" at a local tarball.
// usage: update-lock-integrity.mjs <package-lock.json> <package-name> <tarball>
import {createHash} from "node:crypto";
import {existsSync, readFileSync, writeFileSync} from "node:fs";

const [lockPath, packageName, tarball] = process.argv.slice(2);

if (!lockPath || !packageName || !tarball) {
    console.error("usage: update-lock-integrity.mjs <package-lock.json> <package-name> <tarball>");
    process.exit(2);
}

if (!existsSync(lockPath)) process.exit(0);

const integrity = `sha512-${createHash("sha512").update(readFileSync(tarball)).digest("base64")}`;
const text = readFileSync(lockPath, "utf8");
const escaped = packageName.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
const pattern = new RegExp(`("node_modules/${escaped}"\\s*:\\s*\\{[^{}]*?"integrity"\\s*:\\s*")[^"]+(")`);
const updated = text.replace(pattern, `$1${integrity}$2`);

if (updated !== text) writeFileSync(lockPath, updated);
