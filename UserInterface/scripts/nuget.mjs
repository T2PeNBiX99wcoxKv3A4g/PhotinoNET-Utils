// Resolves the NuGet package cache used by the shared front-end scripts. The global packages
// folder can be redirected through NUGET_PACKAGES or NuGet.Config, so it cannot be assumed to be
// ~/.nuget/packages. obj/project.assets.json records both the folders used by the last restore and
// the exact versions resolved for ranged PackageReference entries.

import {spawnSync} from "node:child_process";
import {existsSync, readFileSync} from "node:fs";
import os from "node:os";
import path from "node:path";

const caches = new Map();

function assetsPath(appRoot) {
    return path.join(appRoot, "obj", "project.assets.json");
}

function readAssets(appRoot) {
    try {
        return JSON.parse(readFileSync(assetsPath(appRoot), "utf8"));
    } catch {
        return null;
    }
}

/** Every package version the last restore resolved, by package id in lower case. */
export function restoredVersions(appRoot) {
    const versions = new Map();

    for (const target of Object.values(readAssets(appRoot)?.targets ?? {})) {
        for (const key of Object.keys(target)) {
            const [id, version] = key.split("/");
            if (id && version && !versions.has(id.toLowerCase())) versions.set(id.toLowerCase(), version);
        }
    }

    return versions;
}

/** NuGet global-packages folders, most authoritative first. */
export function packageFolders(appRoot) {
    if (caches.has(appRoot)) return caches.get(appRoot);

    const folders = [];
    const add = (value) => {
        if (!value) return;
        const folder = path.resolve(value.trim());
        if (!folders.includes(folder)) folders.push(folder);
    };

    add(process.env.NUGET_PACKAGES);
    for (const folder of Object.keys(readAssets(appRoot)?.packageFolders ?? {})) add(folder);

    const locals = spawnSync(
        "dotnet",
        ["nuget", "locals", "global-packages", "--list", "--force-english-output"],
        {encoding: "utf8"},
    );
    if (locals.status === 0) {
        const match = locals.stdout.match(/global-packages:\s*(.+)/m);
        if (match) add(match[1]);
    }

    add(path.join(os.homedir(), ".nuget", "packages"));
    caches.set(appRoot, folders);
    return folders;
}

/** The cached directory of one NuGet package, or null when it has not been restored. */
export function packageDirectory(appRoot, id, version) {
    for (const folder of packageFolders(appRoot)) {
        const directory = path.join(folder, id.toLowerCase(), version);
        if (existsSync(directory)) return directory;
    }

    return null;
}
