// Regenerates the TypeScript view of the translation keys with the shared code generator, for a
// build that does not go through MSBuild. A renamed key breaks the build at every call site,
// because i18n.generated.ts augments the bridge's LocalizationKeys interface.
//
// The generator ships inside the Photino.NET.Utils NuGet package as tools/net11.0/any/
// PhotinoNETUtils.CodeGen.dll. Consumers that still carry a built copy under Libs/CodeGen/<rid>
// keep using that one.
//
// Run from the app's UserInterface directory (`npm run prebuild`). The desktop project's own
// targets write settings.generated.ts from the compiled model after CoreCompile.

import {spawnSync} from "node:child_process";
import {existsSync, readFileSync, readdirSync} from "node:fs";
import os from "node:os";
import path from "node:path";

const uiRoot = process.cwd();
const appRoot = path.resolve(uiRoot, "..");

function legacyGenerator() {
    const binaries = path.join(appRoot, "Libs", "CodeGen");
    const windows = process.platform === "win32";
    const file = windows ? "PhotinoNETUtils.CodeGen.exe" : "PhotinoNETUtils.CodeGen";
    const hostRid = `${windows ? "win" : process.platform === "darwin" ? "osx" : "linux"}-${process.arch}`;

    // The host RID's build is the right one; any other is better than failing outright.
    const rids = existsSync(binaries) ? readdirSync(binaries) : [];
    const rid = rids.includes(hostRid) ? hostRid : rids[0];
    const binary = rid ? path.join(binaries, rid, file) : "";

    return binary && existsSync(binary) ? {command: binary, args: []} : null;
}

function nugetGenerator() {
    const projectName = readdirSync(appRoot).filter((name) => name.endsWith(".csproj")).sort()[0];
    if (!projectName) return null;

    const projectPath = path.join(appRoot, projectName);
    const project = readFileSync(projectPath, "utf8");
    const reference = project.match(
        /<PackageReference\b[^>]*\bInclude="Photino\.NET\.Utils"[^>]*\bVersion="([^"]+)"[^>]*>|<PackageReference\b[^>]*\bVersion="([^"]+)"[^>]*\bInclude="Photino\.NET\.Utils"[^>]*>/i,
    );
    if (!reference) return null;

    let version = reference[1] ?? reference[2];
    let packageFolders = [];
    const assetsPath = path.join(appRoot, "obj", "project.assets.json");

    if (existsSync(assetsPath)) {
        try {
            const assets = JSON.parse(readFileSync(assetsPath, "utf8"));

            for (const target of Object.values(assets.targets ?? {})) {
                for (const key of Object.keys(target)) {
                    const [id, resolved] = key.split("/");
                    if (id.toLowerCase() === "photino.net.utils" && resolved) version = resolved;
                }
            }

            packageFolders = Object.keys(assets.packageFolders ?? {});
        } catch {
            // A malformed or partial restore file falls back to NuGet's configured folder below.
        }
    }

    const candidates = [process.env.NUGET_PACKAGES, ...packageFolders].filter(Boolean);
    const locals = spawnSync(
        "dotnet",
        ["nuget", "locals", "global-packages", "--list", "--force-english-output"],
        {encoding: "utf8"},
    );
    if (locals.status === 0) {
        const match = locals.stdout.match(/global-packages:\s*(.+)/);
        if (match) candidates.push(match[1].trim());
    }
    candidates.push(path.join(os.homedir(), ".nuget", "packages"));

    const seen = new Set();
    for (const candidate of candidates) {
        const folder = path.resolve(candidate);
        if (seen.has(folder)) continue;
        seen.add(folder);

        const binary = path.join(
            folder,
            "photino.net.utils",
            version,
            "tools",
            "net11.0",
            "any",
            "PhotinoNETUtils.CodeGen.dll",
        );
        if (existsSync(binary)) return {command: "dotnet", args: [binary]};
    }

    return null;
}

const generator = legacyGenerator() ?? nugetGenerator();
if (!generator) {
    console.error(
        "Photino.NET.Utils CodeGen not found under Libs/CodeGen or the NuGet package; run dotnet restore first",
    );
    process.exit(1);
}

const result = spawnSync(
    generator.command,
    [
        ...generator.args,
        "--i18n",
        path.join(appRoot, "Resources", "i18n", "en.jsonc"),
        "--i18n-out",
        path.join(uiRoot, "src", "api", "i18n.generated.ts"),
    ],
    {stdio: "inherit"},
);

process.exit(result.status ?? 1);
