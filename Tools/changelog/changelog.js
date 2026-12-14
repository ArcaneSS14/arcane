// SPDX-FileCopyrightText: 2024 Piras314 <92357316+Piras314@users.noreply.github.com>
// SPDX-FileCopyrightText: 2025 Aiden <28298836+Aidenkrz@users.noreply.github.com>
// SPDX-FileCopyrightText: 2025 Piras314 <p1r4s@proton.me>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

// From https://github.com/DeltaV-Station/Delta-v/
// Dependencies
const fs = require("fs");
const path = require("path");
const yaml = require("js-yaml");
const axios = require("axios");
const { getMedia } = require("./media");

// Use GitHub token if available
if (process.env.GITHUB_TOKEN) axios.defaults.headers.common["Authorization"] = `Bearer ${process.env.GITHUB_TOKEN}`;

// Regexes
const HeaderRegex = /^\s*(?::cl:|🆑) *([a-z0-9_\- ,]+)?\s+/im; // :cl: or 🆑 [0] followed by optional author name [1]
const EntryRegex = /^ *[*-]? *(add|remove|tweak|fix): *([^\n\r]+)\r?$/img; // * or - followed by change type [0] and change message [1]
const CommentRegex = /<!--.*?-->/gs; // HTML comments

// Main function
async function main() {
    const repository = process.env.GITHUB_REPOSITORY;
    const prNumber = process.env.PR_NUMBER;
    if (!repository || !/^\d+$/.test(prNumber || "")) {
        throw new Error("GITHUB_REPOSITORY and a numeric PR_NUMBER are required");
    }

    const response = await axios.get(`https://api.github.com/repos/${repository}/pulls/${prNumber}`, { timeout: 30000 });
    const filePath = changelogPath();
    const data = readChangelog(filePath);
    const branch = process.env.CHANGELOG_BRANCH || "master";
    const entries = appendPullRequests(data, [response.data], repository, branch);
    if (entries.length) writeChangelog(filePath, data);
}

function buildEntry(pr, id) {
    const { merged_at, body, user, number, html_url } = pr;

    // Remove comments from the body
    const commentlessBody = (body || "").replace(CommentRegex, '');

    // Get author
    const headerMatch = HeaderRegex.exec(commentlessBody);
    if (!headerMatch) {
        console.log("No changelog entry found, skipping");
        return null;
    }

    let author = headerMatch[1];
    if (!author) {
        console.log("No author found, setting it to author of the PR\n");
        author = user.login;
    }

    // Get all changes from the body
    const entries = getChanges(commentlessBody);
    if (entries.length === 0) {
        console.log("No valid changes found, skipping");
        return null;
    }

    // Time is something like 2021-08-29T20:00:00Z
    // Time should be something like 2023-02-18T00:00:00.0000000+00:00
    let time = merged_at;
    if (time)
    {
        time = time.replace("z", ".0000000+00:00").replace("Z", ".0000000+00:00");
    }
    else
    {
        console.log("Pull request was not merged, skipping");
        return null;
    }


    // Construct changelog yml entry
    const entry = {
        author: author,
        changes: entries,
        id: id,
        time: time,
        prNumber: number, // Arcane
        url: html_url,
    };

    const media = getMedia(body);
    if (media.length) entry.media = media;

    return entry;
}


// Code chunking

// Get all changes from the PR body
function getChanges(body) {
    const matches = [];
    const entries = [];

    for (const match of body.matchAll(EntryRegex)) {
        matches.push([match[1], match[2]]);
    }

    if (!matches)
    {
        console.log("No changes found, skipping");
        return;
    }


    // Check change types and construct changelog entry
    matches.forEach((entry) => {
        let type;

        switch (entry[0].toLowerCase()) {
            case "add":
                type = "Add";
                break;
            case "remove":
                type = "Remove";
                break;
            case "tweak":
                type = "Tweak";
                break;
            case "fix":
                type = "Fix";
                break;
            default:
                break;
        }

        if (type) {
            entries.push({
                type: type,
                message: entry[1].trimEnd(),
            });
        }
    });

    return entries;
}

function changelogPath() {
    return path.resolve(__dirname, "../..", process.env.CHANGELOG_DIR || "Resources/Changelog/ArcaneChangelog.yml");
}

function readChangelog(filePath) {
    if (!fs.existsSync(filePath)) return { Name: "Arcane", Order: -2, Entries: [] };
    const data = yaml.load(fs.readFileSync(filePath, "utf8"));
    if (!data || !Array.isArray(data.Entries)) {
        throw new Error(`Invalid changelog: ${filePath} must contain an Entries list`);
    }
    return data;
}

function appendPullRequests(data, prs, repository, branch) {
    const existingNumbers = new Set();
    const existingUrls = new Set();
    for (const entry of data.Entries) {
        if (entry.prNumber) existingNumbers.add(Number(entry.prNumber));
        if (entry.url) existingUrls.add(entry.url.replace(/\/$/, "").toLowerCase());
    }

    let nextId = Math.max(0, ...data.Entries.map(entry => entry.id)) + 1;
    if (!Number.isSafeInteger(nextId)) throw new Error("Invalid changelog entry IDs");
    const added = [];
    const ordered = [...prs].sort((a, b) => Date.parse(a.merged_at) - Date.parse(b.merged_at) || a.number - b.number);
    for (const pr of ordered) {
        if (!pr.merged_at || pr.base?.ref !== branch
            || pr.base?.repo?.full_name?.toLowerCase() !== repository.toLowerCase()) continue;
        const url = pr.html_url.replace(/\/$/, "").toLowerCase();
        if (existingNumbers.has(pr.number) || existingUrls.has(url)) continue;

        const entry = buildEntry(pr, nextId);
        if (!entry) {
            console.log(`PR #${pr.number}: no valid changelog, skipping`);
            continue;
        }
        nextId++;
        added.push(entry);
        existingNumbers.add(pr.number);
        existingUrls.add(url);
        console.log(`Added changelog ${entry.id} from PR #${pr.number}`);
    }
    data.Entries.push(...added);
    return added;
}

function writeChangelog(filePath, data) {
    const { Entries, ...metadata } = data;
    fs.writeFileSync(
        filePath,
        yaml.dump(metadata, { indent: 2 }) + "Entries:\n" + yaml.dump(Entries, { indent: 2 })
    );
}

module.exports = { appendPullRequests, buildEntry, changelogPath, readChangelog, writeChangelog };

if (require.main === module) {
    main().catch((err) => {
        console.error("Fatal error:", err.message || err);
        process.exitCode = 1;
    });
}
