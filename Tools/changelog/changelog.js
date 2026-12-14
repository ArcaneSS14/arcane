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
    if (!fs.existsSync(filePath)) return { Name: "Arcane", Order: -2, Entries: [] };
    const data = yaml.load(fs.readFileSync(filePath, "utf8"));
    if (!data || !Array.isArray(data.Entries))
        throw new Error("Invalid changelog: " + filePath + " must contain an Entries list");
    for (const entry of data.Entries) {
        if (!entry || !Number.isSafeInteger(entry.id) || entry.id < 0)
            throw new Error("Invalid changelog entry ID in " + filePath);
    }
    return data;
}

function writeChangelog(filePath, data) {
    const { Entries, ...metadata } = data;
    const content = (Object.keys(metadata).length ? yaml.dump(metadata, { indent: 2 }) : "")
        + (Entries.length ? "Entries:\n" + yaml.dump(Entries, { indent: 2 }) : "Entries: []\n");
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

function fingerprint(entry) {
    const time = Date.parse(entry.time);
    if (!Number.isFinite(time) || typeof entry.author !== "string" || !Array.isArray(entry.changes)) return null;
    if (entry.changes.some(change => !change || typeof change.type !== "string" || typeof change.message !== "string")) return null;
    return JSON.stringify([time, entry.author.trimEnd(), entry.changes.map(change => [change.type, change.message.trimEnd()])]);
}

function legacyFingerprint(pr) {
    // Reproduce the former collector's author fallback and entry selection only for identity migration.
    // In particular, names outside its ASCII pattern were recorded as the GitHub login.
    const body = (pr.body || "").replace(/<!--.*?-->/gs, "");
    const header = /^\s*(?::cl:|🆑) *([a-z0-9_\- ,]+)?\s+/im.exec(body);
    if (!header) return null;
    const changes = [...body.matchAll(/^ *[*-]? *(add|remove|tweak|fix): *([^\n\r]+)\r?$/img)]
        .map(match => ({ type: Types[match[1].toLowerCase()], message: match[2] }));
    return fingerprint({ time: pr.merged_at, author: header[1] || pr.user?.login, changes });
}

function identifyExistingEntries(data, prs, repository) {
    const legacy = data.Entries.filter(entry => !entry.prNumber && !entry.url);
    const matches = new Map(legacy.map(entry => [entry, new Set()]));
    for (const pr of prs) {
        const sameTime = legacy.filter(entry => Date.parse(entry.time) === Date.parse(pr.merged_at));
        if (!sameTime.length) continue;
        const signatures = new Set([legacyFingerprint(pr)]);
        try {
            const parsed = parsePullRequest(pr, repository);
            if (parsed) signatures.add(fingerprint(parsed));
        } catch { /* An already published record may use the former CL syntax. */ }
        signatures.delete(null);
        const exact = sameTime.filter(entry => signatures.has(fingerprint(entry)));
        if (exact.length > 1)
            throw new Error("Ambiguous legacy changelog: PR #" + pr.number + " matches entries " + exact.map(entry => entry.id).join(", "));
        for (const entry of exact) matches.get(entry).add(pr.number);
    }
    for (const [entry, numbers] of matches) {
        if (numbers.size > 1)
            throw new Error("Ambiguous legacy changelog entry " + entry.id + ": PRs " + [...numbers].join(", "));
    }
    const unresolvedTimes = new Set(legacy.filter(entry => !matches.get(entry).size).map(entry => Date.parse(entry.time)));
    const unresolved = new Set(prs.filter(pr => unresolvedTimes.has(Date.parse(pr.merged_at))).map(pr => pr.number));

    const byNumber = new Map(prs.map(pr => [pr.number, pr]));
    const byUrl = new Map(prs.map(pr => [normalizeUrl(pullRequestUrl(repository, pr.number)), pr]));
    const migrations = [];
    for (const entry of data.Entries) {
        const fromNumber = entry.prNumber ? byNumber.get(Number(entry.prNumber)) : undefined;
        const fromUrl = entry.url ? byUrl.get(normalizeUrl(entry.url)) : undefined;
        if (fromNumber && fromUrl && fromNumber.number !== fromUrl.number)
            throw new Error("Conflicting PR identities in changelog entry " + entry.id);
        const matchedNumber = matches.get(entry)?.values().next().value;
        const pr = fromNumber || fromUrl || byNumber.get(matchedNumber);
        if (!pr) continue;
        const fields = [];
        if (!entry.prNumber) { entry.prNumber = pr.number; fields.push("prNumber"); }
        if (!entry.url) { entry.url = pullRequestUrl(repository, pr.number); fields.push("url"); }
        if (fields.length) migrations.push({ id: entry.id, prNumber: pr.number, fields });
    }
    return { migrations, unresolved };
}

async function github(route, { request = fetch, sleep = delay } = {}) {
    const headers = { Accept: "application/vnd.github+json", "X-GitHub-Api-Version": "2022-11-28" };
    if (process.env.GITHUB_TOKEN) headers.Authorization = "Bearer " + process.env.GITHUB_TOKEN;
    const origin = process.env.GITHUB_API_URL || "https://api.github.com";
    for (let attempt = 0; attempt < 4; attempt++) {
        let response;
        try {
            response = await request(origin + route, { headers, signal: AbortSignal.timeout(30000) });
        } catch {
            if (attempt === 3) throw new Error("GitHub request failed after four attempts");
            await sleep(500 * 2 ** attempt);
            continue;
        }
        if (response.ok) {
            try { return await response.json(); }
            catch {
                if (attempt === 3) throw new Error("GitHub returned an incomplete JSON response after four attempts");
                await sleep(500 * 2 ** attempt);
                continue;
            }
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
    if (!options.reconcile) {
        const number = Number(options.prNumber || process.env.PR_NUMBER);
        if (!Number.isSafeInteger(number) || number < 1) throw new Error("PR_NUMBER or --reconcile is required");
        return [await github("/repos/" + repository + "/pulls/" + number, options)];
    }
    const result = [];
    for (let page = 1; ; page++) {
        // All states and immutable creation order avoid page shifts when old PRs are edited or closed.
        // Every run scans the whole history, so a later correction never falls behind a timestamp cursor.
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
    const data = structuredClone(original);
    const { migrations, unresolved } = identifyExistingEntries(data, ordered, repository);
    const numbers = new Set(data.Entries.filter(entry => entry.prNumber).map(entry => Number(entry.prNumber)));
    const urls = new Set(data.Entries.filter(entry => entry.url).map(entry => normalizeUrl(entry.url)));
    let maxId = data.Entries.reduce((max, entry) => Math.max(max, entry.id), 0);
    const added = [];
    const invalid = [];
    const skipped = [];
    for (const pr of ordered) {
        if (numbers.has(pr.number) || urls.has(normalizeUrl(pullRequestUrl(repository, pr.number)))) continue;
        let entry;
        try {
            entry = parsePullRequest(pr, repository);
        } catch (error) {
            invalid.push(pr.number);
            skipped.push({ number: pr.number, reason: "Некорректный или незаполненный CL", detail: error.message });
            continue;
        }
        if (!entry) {
            skipped.push({ number: pr.number, reason: "Нет видимого блока CL (отсутствует или закомментирован)" });
            continue;
        }
        if (unresolved.has(pr.number))
            throw new Error("Cannot identify legacy changelog at the merge time of PR #" + pr.number + "; refusing to append a possible duplicate");
        if (options.snapshot && !await belongsToSnapshot(pr, options.snapshot, repository, options)) {
            skipped.push({ number: pr.number, reason: "Merge не входит в выбранную ревизию" });
            continue;
        }
        if (!Number.isSafeInteger(maxId + 1)) throw new Error("Changelog entry IDs exceed the safe integer range");
        entry.id = ++maxId;
        added.push(entry);
        numbers.add(pr.number);
        urls.add(normalizeUrl(entry.url));
    }
    // Do not reorder or rewrite historical values, even when recovering a much older merge.
    data.Entries.push(...added);
    return { data, added, migrations, invalid, skipped };
}

function report(result, repository, dryRun) {
    const action = dryRun ? "Planned" : "Added";
    console.log("Checked " + result.checked + " PRs; " + action.toLowerCase() + " " + result.added
        + " entries; identified " + result.migrated + " existing entries; wrote " + result.writes + " journals.");
    for (const entry of result.entries) console.log(action + " changelog " + entry.id + " from PR #" + entry.prNumber);
    for (const item of result.migrations)
        console.log((dryRun ? "Would identify" : "Identified") + " changelog " + item.id + " as PR #" + item.prNumber);
    for (const item of result.skipped) {
        console.log("Skipped PR #" + item.number + ": " + item.reason);
        if (item.detail) console.error("PR #" + item.number + ": " + item.detail.replace(/[\r\n]/g, " "));
    }
    if (process.env.GITHUB_STEP_SUMMARY) {
        const summary = ["### Сверка CL Arcane", dryRun ? "Предварительная проверка; журнал не изменён." : "",
            "Проверено PR: " + result.checked + ". Новых записей: " + result.added + ". Дополнена атрибуция: "
                + result.migrated + ". Пропущено: " + result.skipped.length + ".",
            ...result.skipped.map(item => "- [PR #" + item.number + "](" + pullRequestUrl(repository, item.number) + ") — " + item.reason + "."), ""];
        fs.appendFileSync(process.env.GITHUB_STEP_SUMMARY, summary.join("\n") + "\n");
    }
}

async function main(options = {}) {
    const repository = options.repository || process.env.GITHUB_REPOSITORY;
    if (!/^[\w.-]+\/[\w.-]+$/.test(repository || "")) throw new Error("GITHUB_REPOSITORY is required");
    const branch = process.env.CHANGELOG_BASE_BRANCH || process.env.CHANGELOG_BRANCH || "master";
    if (options.snapshot && !/^[a-f0-9]{40}$/i.test(options.snapshot)) throw new Error("--snapshot must be a full commit SHA");
    const file = options.file || changelogPath();
    const original = readChangelog(file);
    const prs = await collectPullRequests(repository, options);
    const plan = await reconcileChangelog(original, prs, repository, branch, options);
    if (plan.invalid.length && !options.reconcile && !options.input)
        throw new Error("Invalid changelog in PR #" + plan.invalid.join(", #"));
    const changed = plan.added.length > 0 || plan.migrations.length > 0;
    // All list and ancestry requests must succeed before the only persistent mutation.
    let writes = 0;
    if (changed && !options.dryRun) {
        writeChangelog(file, plan.data);
        writes = 1;
    }
    const result = { checked: prs.length, added: plan.added.length, migrated: plan.migrations.length, writes,
        invalid: plan.invalid, skipped: plan.skipped, entries: plan.added, migrations: plan.migrations };
    report(result, repository, options.dryRun);
    return result;
}

function runCli(args = process.argv.slice(2), defaults = {}) {
    const options = { ...defaults };
    const values = { "--input": "input", "--snapshot": "snapshot", "--file": "file" };
    for (let i = 0; i < args.length; i++) {
        if (args[i] === "--reconcile") options.reconcile = true;
        else if (args[i] === "--dry-run") options.dryRun = true;
        else if (values[args[i]]) {
            const flag = args[i];
            if (!args[i + 1] || args[i + 1].startsWith("--")) throw new Error("Missing value for " + flag);
            options[values[flag]] = args[++i];
        } else throw new Error("Unknown argument: " + args[i]);
    }
    return main(options);
}

module.exports = { main, runCli, getChanges, parsePullRequest, changelogPath, readChangelog, writeChangelog,
    github, collectPullRequests, reconcileChangelog };

if (require.main === module) {
    Promise.resolve().then(() => runCli()).catch(error => {
        console.error("Fatal error:", error.message || error);
        process.exitCode = 1;
    });
}
