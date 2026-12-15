// SPDX-FileCopyrightText: 2024 Piras314 <92357316+Piras314@users.noreply.github.com>
// SPDX-FileCopyrightText: 2025 Aiden <28298836+Aidenkrz@users.noreply.github.com>
// SPDX-FileCopyrightText: 2025 Piras314 <p1r4s@proton.me>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

// Originally from DeltaV-Station/Delta-v; collector rewritten by deltanedas.
// Reconciliation adapted from ArcaneSS14/arcane-new#100 at 84d8d88e07bafba5f03a78ea95d71ad09bb0c6ed.
const fs = require("node:fs");
const path = require("node:path");
const { execFileSync } = require("node:child_process");
const { randomUUID } = require("node:crypto");
const yaml = require("js-yaml");
const { getMedia, visibleMarkdown, withoutInlineCode } = require("./media");

const Types = { add: "Add", feature: "Add", remove: "Remove", tweak: "Tweak", fix: "Fix", bugfix: "Fix", bug: "Fix" };
const RepositoryRoot = path.resolve(__dirname, "../..");
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));

function getChanges(body) {
    const changes = [];
    let previous;
    for (const line of body.split(/\r?\n/)) {
        if (/^ {0,3}#{1,6}\s/.test(line)) break;
        if (!line.trim()) continue;
        const change = /^\s*[-*]?\s*(add|feature|remove|tweak|fix|bugfix|bug):\s*(.+?)\s*$/i.exec(line);
        if (change) {
            const message = change[2].trim();
            if (!message) throw new Error("Changelog messages must not be empty");
            if (/^(?:(Added|Removed|Changed|Fixed) fun!|(Добавлено|Убрано|Изменено|Исправлено) веселье\.)$/i.test(message))
                throw new Error("Replace the template changelog examples with actual changes");
            previous = { type: Types[change[1].toLowerCase()], message };
            changes.push(previous);
            continue;
        }
        if (/^\s{2,}\S/.test(line) && previous) {
            previous.message += "\n" + line.trim();
            continue;
        }
        throw new Error("Invalid changelog line: " + line.slice(0, 160));
    }
    return changes;
}

function pullRequestUrl(repository, number) {
    return "https://github.com/" + repository + "/pull/" + number;
}

function parsePullRequest(pr, repository) {
    const visible = visibleMarkdown(pr.body);
    // Keep inline code in change messages, but do not mistake code examples for CL headers.
    const headers = [...withoutInlineCode(visible).matchAll(/^ {0,3}(?::cl:|🆑)/gim)];
    if (headers.length > 1)
        throw new Error("Only one visible CL block is supported; combine all entries under one :cl: or 🆑 header");
    if (!headers.length) return null;
    const header = /^ {0,3}(?::cl:|🆑)[ \t]*([^\r\n]*)(?:\r?\n([\s\S]*))?$/i.exec(visible.slice(headers[0].index));
    const changes = getChanges(header[2] || "");
    if (!changes.length) throw new Error("The changelog header has no entries");
    const timestamp = new Date(pr.merged_at);
    if (!Number.isFinite(timestamp.getTime())) throw new Error("Invalid merge date");
    const author = header[1].trim() || pr.user?.login;
    if (!author) throw new Error("The pull request has no author");
    const entry = {
        author,
        changes,
        id: -1,
        time: timestamp.toISOString().replace("Z", "0000+00:00"),
        prNumber: pr.number,
        url: pullRequestUrl(repository, pr.number),
    };
    const media = getMedia(pr.body);
    if (media.length) entry.media = media;
    return entry;
}

function changelogPath() {
    return path.resolve(RepositoryRoot, process.env.CHANGELOG_DIR || "Resources/Changelog/ArcaneChangelog.yml");
}

function readChangelog(filePath) {
    const content = fs.readFileSync(filePath, "utf8");
    const data = yaml.load(content);
    if (!data || !Array.isArray(data.Entries) || !data.Entries.length)
        throw new Error("Expected an existing changelog with entries: " + filePath);
    const ids = new Set();
    for (const entry of data.Entries) {
        if (!entry || !Number.isSafeInteger(entry.id) || entry.id < 0 || ids.has(entry.id))
            throw new Error("Missing or duplicate changelog entry ID in " + filePath);
        ids.add(entry.id);
    }
    return { content, data };
}

function appendChangelog(filePath, original, entries) {
    const header = /^(?:\uFEFF)?Entries: *(?:#.*)?(\r?\n)/m.exec(original.content);
    if (!header)
        throw new Error("Expected Entries to be a block sequence in " + filePath);

    const start = header.index + header[0].length;
    const tail = original.content.slice(start);
    const first = /^(?: *(?:#.*)?\r?\n)*( *)-(?=\s|$)[^\r\n]*(?:\r?\n|$)/.exec(tail);
    if (!first)
        throw new Error("Cannot locate the start of Entries in " + filePath);

    const indent = first[1];
    // Stop at the next key or document end, leaving the original text untouched.
    const boundary = new RegExp("^ {0," + indent.length + "}(?!-(?:\\s|$))[^ \\t\\r\\n#]", "m");
    const next = tail.slice(first[0].length).search(boundary);
    const offset = next < 0 ? original.content.length : start + first[0].length + next;
    const before = original.content.slice(0, offset);
    const newline = header[1];
    const separator = before.endsWith("\n") ? "" : newline;
    const added = yaml.dump(entries, { indent: 2 }).replace(/^(?=.)/gm, indent).replace(/\n/g, newline);
    const content = before + separator + added + original.content.slice(offset);
    const expected = { ...original.data, Entries: [...original.data.Entries, ...entries] };
    if (JSON.stringify(yaml.load(content)) !== JSON.stringify(expected))
        throw new Error("Cannot append entries without changing the existing journal");
    const temporary = filePath + "." + randomUUID() + ".tmp";
    try {
        fs.writeFileSync(temporary, content, { encoding: "utf8", flag: "wx" });
        fs.renameSync(temporary, filePath);
    } finally {
        fs.rmSync(temporary, { force: true });
    }
}

function normalizeUrl(url) {
    return typeof url === "string" ? url.replace(/\/$/, "").toLowerCase() : undefined;
}

async function github(route, { request = fetch, sleep = delay } = {}) {
    const headers = { Accept: "application/vnd.github+json", "X-GitHub-Api-Version": "2022-11-28" };
    if (process.env.GITHUB_TOKEN) headers.Authorization = "Bearer " + process.env.GITHUB_TOKEN;
    const origin = process.env.GITHUB_API_URL || "https://api.github.com";
    for (let attempt = 0; attempt < 4; attempt++) {
        let response;
        try {
            response = await request(origin + route, { headers, signal: AbortSignal.timeout(30000) });
            if (response.ok) return await response.json();
        } catch {
            if (attempt === 3) throw new Error(response?.ok
                ? "GitHub returned an incomplete JSON response after four attempts"
                : "GitHub request failed after four attempts");
            await sleep(500 * 2 ** attempt);
            continue;
        }
        const limited = response.status === 429 || (response.status === 403 && response.headers?.get("retry-after"));
        if ((limited || response.status >= 500) && attempt < 3) {
            const seconds = Number(response.headers?.get("retry-after") || 2 ** attempt);
            if (!Number.isFinite(seconds) || seconds < 0 || seconds > 60)
                throw new Error("GitHub retry delay exceeds the retry budget");
            await sleep(Math.max(seconds, 0.1) * 1000);
            continue;
        }
        throw new Error("GitHub request failed (HTTP " + response.status + ")");
    }
}

async function collectPullRequests(repository, options) {
    if (options.input) {
        const prs = JSON.parse(fs.readFileSync(options.input, "utf8"));
        if (!Array.isArray(prs)) throw new Error("The input file must contain a pull request list");
        return prs;
    }
    const result = [];
    for (let page = 1; ; page++) {
        // All states and immutable creation order avoid page shifts when old PRs are edited or closed.
        const query = new URLSearchParams({ state: "all", sort: "created", direction: "asc", per_page: "100", page: String(page) });
        const prs = await github("/repos/" + repository + "/pulls?" + query, options);
        if (!Array.isArray(prs)) throw new Error("GitHub returned an invalid PR page");
        result.push(...prs);
        if (prs.length < 100) return result;
    }
}

async function belongsToSnapshot(pr, snapshot, repository, options) {
    if (!/^[a-f0-9]{40}$/i.test(pr.merge_commit_sha || ""))
        throw new Error("PR #" + pr.number + " has no valid merge commit for snapshot verification");
    if (options.input) {
        try {
            execFileSync("git", ["merge-base", "--is-ancestor", pr.merge_commit_sha, snapshot], {
                cwd: RepositoryRoot,
                env: { ...process.env, GIT_NO_LAZY_FETCH: "1" },
                stdio: ["ignore", "ignore", "pipe"],
                timeout: 30000,
            });
            return true;
        } catch (error) {
            if (error.status === 1) return false;
            throw new Error("Cannot verify PR #" + pr.number + " against the local snapshot; its Git objects must be available");
        }
    }
    const comparison = await github("/repos/" + repository + "/compare/" + pr.merge_commit_sha + "..." + snapshot, options);
    if (["ahead", "identical"].includes(comparison?.status)) return true;
    if (["behind", "diverged"].includes(comparison?.status)) return false;
    throw new Error("GitHub returned an invalid commit comparison");
}

async function reconcileChangelog(original, prs, repository, branch, options = {}) {
    const byNumber = new Map();
    for (const pr of prs) {
        if (!pr || !Number.isSafeInteger(pr.number) || pr.number < 1 || !pr.base?.ref || !pr.base?.repo?.full_name)
            throw new Error("Invalid pull request record");
        if (!pr.merged_at || pr.base.ref !== branch || pr.base.repo.full_name.toLowerCase() !== repository.toLowerCase()) continue;
        if (!Number.isFinite(Date.parse(pr.merged_at))) throw new Error("Invalid merge date for PR #" + pr.number);
        byNumber.set(pr.number, pr);
    }
    const ordered = [...byNumber.values()].sort((a, b) => Date.parse(a.merged_at) - Date.parse(b.merged_at) || a.number - b.number);
    const numbers = new Set(original.Entries.filter(entry => entry.prNumber).map(entry => Number(entry.prNumber)));
    const urls = new Set(original.Entries.filter(entry => entry.url).map(entry => normalizeUrl(entry.url)));
    let maxId = original.Entries.reduce((max, entry) => Math.max(max, entry.id), 0);
    const added = [];
    const skipped = [];
    for (const pr of ordered) {
        if (numbers.has(pr.number) || urls.has(normalizeUrl(pullRequestUrl(repository, pr.number)))) continue;
        let entry;
        try {
            entry = parsePullRequest(pr, repository);
        } catch (error) {
            skipped.push({ number: pr.number, reason: "Некорректный или незаполненный CL", detail: error.message });
            continue;
        }
        if (!entry) continue;
        if (options.snapshot && !await belongsToSnapshot(pr, options.snapshot, repository, options)) {
            skipped.push({ number: pr.number, reason: "Merge не входит в выбранную ревизию" });
            continue;
        }
        if (!Number.isSafeInteger(maxId + 1)) throw new Error("Changelog entry IDs exceed the safe integer range");
        entry.id = ++maxId;
        added.push(entry);
    }
    return { added, skipped };
}

async function main(options = {}) {
    const repository = options.repository || process.env.GITHUB_REPOSITORY;
    if (!/^[\w.-]+\/[\w.-]+$/.test(repository || "")) throw new Error("GITHUB_REPOSITORY is required");
    const branch = process.env.CHANGELOG_BASE_BRANCH || "master";
    if (!/^[a-f0-9]{40}$/i.test(options.snapshot || "")) throw new Error("--snapshot must be a full commit SHA");
    const file = options.file || changelogPath();
    const original = readChangelog(file);
    const prs = await collectPullRequests(repository, options);
    const { added, skipped } = await reconcileChangelog(original.data, prs, repository, branch, options);
    if (added.length && !options.dryRun) appendChangelog(file, original, added);
    console.log("Checked " + prs.length + " PRs; " + (options.dryRun ? "planned " : "added ") + added.length + " entries.");
    for (const entry of added) console.log("PR #" + entry.prNumber + " → changelog #" + entry.id);
    for (const item of skipped) console.log("Skipped PR #" + item.number + ": " + item.reason + (item.detail ? " — " + item.detail.replace(/[\r\n]/g, " ") : ""));
    return { added, skipped };
}

function runCli(args = process.argv.slice(2), defaults = {}) {
    const options = { ...defaults };
    const values = { "--input": "input", "--snapshot": "snapshot", "--file": "file" };
    for (let i = 0; i < args.length; i++) {
        if (args[i] === "--dry-run") options.dryRun = true;
        else if (values[args[i]]) {
            const flag = args[i];
            if (!args[i + 1] || args[i + 1].startsWith("--")) throw new Error("Missing value for " + flag);
            options[values[flag]] = args[++i];
        } else throw new Error("Unknown argument: " + args[i]);
    }
    return main(options);
}

module.exports = { main, runCli, getChanges, parsePullRequest, changelogPath, readChangelog, appendChangelog,
    github, collectPullRequests, reconcileChangelog };

if (require.main === module) {
    Promise.resolve().then(() => runCli()).catch(error => {
        console.error("Fatal error:", error.message || error);
        process.exitCode = 1;
    });
}
