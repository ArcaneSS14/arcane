// SPDX-License-Identifier: AGPL-3.0-or-later

const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { test } = require("node:test");
const { appendPullRequests, readChangelog, writeChangelog } = require("./changelog");
const { getMergedPRs, getStartDate } = require("./batch_changelog");

const repository = "ArcaneSS14/arcane";
const boundary = "2026-11-29T04:10:25Z";

function pr(number, overrides = {}) {
    return {
        number,
        merged_at: boundary,
        updated_at: boundary,
        html_url: `https://github.com/${repository}/pull/${number}`,
        user: { login: "fallback-author" },
        base: { ref: "master", repo: { full_name: repository } },
        body: ":cl: Author\n- fix: A player-visible fix.\n",
        ...overrides,
    };
}

test("recovery keeps existing entries and deduplicates by PR number or URL", () => {
    const data = {
        Name: "Arcane", Order: -2, Custom: "preserved",
        Entries: [
            { id: 8, prNumber: 1, author: "Original", time: boundary, changes: [], media: ["https://example.com/old.png"] },
            { id: 12, url: pr(2).html_url, time: boundary, changes: [] },
        ],
    };
    const before = structuredClone(data);
    const prs = [pr(3), pr(1), pr(2), pr(3)];
    const added = appendPullRequests(data, prs, repository, "master");
    assert.deepEqual(added.map(entry => [entry.id, entry.prNumber]), [[13, 3]]);
    assert.deepEqual(data.Entries.slice(0, 2), before.Entries);
    assert.equal(data.Custom, "preserved");
    assert.deepEqual(appendPullRequests(data, prs, repository, "master"), []);
    assert.equal(data.Entries.length, 3);
});

test("only merged PRs from the target branch and repository produce entries", () => {
    const data = { Entries: [] };
    const added = appendPullRequests(data, [
        pr(1, { merged_at: null }),
        pr(2, { base: { ref: "testing", repo: { full_name: repository } } }),
        pr(3, { base: { ref: "master", repo: { full_name: "another/repository" } } }),
        pr(4, { body: "<!-- :cl:\n- add: Example -->\n- fix: No published header.\n" }),
        pr(5),
    ], repository, "master");
    assert.deepEqual(added.map(entry => entry.prNumber), [5]);
});

test("recovery preserves explicit authors and media and assigns IDs by merge time", () => {
    const data = { Entries: [] };
    const added = appendPullRequests(data, [
        pr(2, { merged_at: "2026-12-01T12:00:00Z" }),
        pr(1, { body: "## Медиа\nhttps://example.com/preview.webm\n\n:cl: NamedAuthor\n- add: New content.\n" }),
    ], repository, "master");
    assert.deepEqual(added.map(entry => [entry.id, entry.prNumber]), [[1, 1], [2, 2]]);
    assert.equal(added[0].author, "NamedAuthor");
    assert.deepEqual(added[0].media, ["https://example.com/preview.webm"]);
    assert.equal(added[0].time, "2026-11-29T04:10:25.0000000+00:00");
});

test("writing a recovered file preserves metadata and all existing entry values", (context) => {
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), "arcane-changelog-"));
    context.after(() => fs.rmSync(directory, { recursive: true, force: true }));
    const file = path.join(directory, "Changelog.yml");
    const data = { Name: "Existing name", Order: -3, Custom: { value: true }, Entries: [] };
    appendPullRequests(data, [pr(1)], repository, "master");
    writeChangelog(file, data);
    assert.deepEqual(readChangelog(file), data);
});

test("the resume date is inclusive and may be overridden for older recovery", async () => {
    const data = { Entries: [{ id: 1, time: "2026-11-29T04:10:25.0000000+00:00" }] };
    const since = getStartDate(data);
    assert.equal(since.toISOString(), "2026-11-29T04:10:25.000Z");
    assert.equal(getStartDate(data, "2026-11-01").toISOString(), "2026-11-01T00:00:00.000Z");
    assert.throws(() => getStartDate(data, "invalid"), /START_DATE/);
    const client = { get: async () => ({ data: [pr(1), pr(2, { merged_at: "2026-11-29T04:10:24Z" })] }) };
    const prs = await getMergedPRs(repository, "master", since, client);
    assert.deepEqual(prs.map(item => item.number), [1]);
});

test("closed PR discovery paginates without the Search API result cap", async () => {
    const calls = [];
    const client = {
        get: async (url, options) => {
            calls.push([url, options.params]);
            const page = options.params.page;
            return { data: page <= 10
                ? Array.from({ length: 100 }, (_, index) => pr((page - 1) * 100 + index + 1))
                : [pr(1001)] };
        },
    };
    const prs = await getMergedPRs(repository, "master", new Date(boundary), client);
    assert.equal(prs.length, 1001);
    assert.equal(calls.length, 11);
    assert.equal(calls[0][0], `https://api.github.com/repos/${repository}/pulls`);
    assert.equal(calls[0][1].base, "master");
});

test("an API failure on a later page rejects the whole recovery", async () => {
    const client = {
        get: async (_url, options) => {
            if (options.params.page === 2) throw new Error("GitHub unavailable");
            return { data: Array.from({ length: 100 }, (_, index) => pr(index + 1)) };
        },
    };
    await assert.rejects(getMergedPRs(repository, "master", new Date(boundary), client), /GitHub unavailable/);
});
