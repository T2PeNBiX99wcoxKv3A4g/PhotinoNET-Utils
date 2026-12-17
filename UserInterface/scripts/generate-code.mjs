// Regenerates the TypeScript view of the translation keys with the shared code generator, for a
// build that does not go through MSBuild. A renamed key breaks the build at every call site,
// because i18n.generated.ts augments the bridge's LocalizationKeys interface.
//
// The generator ships inside the Photino.NET.Utils NuGet package as tools/<tfm>/any/
// PhotinoNETUtils.CodeGen.dll and runs with the dotnet host.
//
// Run from the app's UserInterface directory (`npm run prebuild`). The desktop project's own
// targets write settings.generated.ts from the compiled model after CoreCompile.

import {spawnSync} from "node:child_process";
import {existsSync, readFileSync, readdirSync} from "node:fs";
import path from "node:path";
import {packageDirectory, restoredVersions} from "./nuget.mjs";

const uiRoot = process.cwd();
const appRoot = path.resolve(uiRoot, "..");

function findCodeGen(directory) {
    const tools = path.join(directory, "tools");
    if (!existsSync(tools)) return null;

    for (const entry of readdirSync(tools, {recursive: true})) {
        const relative = typeof entry === "string" ? entry : entry.name;
        if (relative.endsWith("PhotinoNETUtils.CodeGen.dll")) return path.join(tools, relative);
    }

    return null;
}

const projectName = readdirSync(appRoot).filter((name) => name.endsWith(".csproj")).sort()[0];
if (!projectName) {
    console.error(`No .csproj found under ${appRoot}`);
    process.exit(1);
}

const project = readFileSync(path.join(appRoot, projectName), "utf8");
const reference = [...project.matchAll(/<PackageReference\b[^>]*>/gi)]
    .map((match) => match[0])
    .find((tag) => /\bInclude="Photino\.NET\.Utils"/i.test(tag));
if (!reference) {
    console.error(`Photino.NET.Utils is not referenced by ${projectName}`);
    process.exit(1);
}

const declaredVersion = reference.match(/\bVersion="([^"]+)"/i)?.[1];
const version = restoredVersions(appRoot).get("photino.net.utils") ?? declaredVersion;
if (!version) {
    console.error("Photino.NET.Utils has no version");
    process.exit(1);
}

const directory = packageDirectory(appRoot, "Photino.NET.Utils", version);
const binary = directory ? findCodeGen(directory) : null;
if (!binary) {
    console.error(`Photino.NET.Utils ${version} CodeGen not found in the NuGet package cache; run dotnet restore first`);
    process.exit(1);
}

const result = spawnSync(
    "dotnet",
    [
        binary,
        "--i18n",
        path.join(appRoot, "Resources", "i18n", "en.jsonc"),
        "--i18n-out",
        path.join(uiRoot, "src", "api", "i18n.generated.ts"),
    ],
    {stdio: "inherit"},
);

process.exit(result.status ?? 1);
