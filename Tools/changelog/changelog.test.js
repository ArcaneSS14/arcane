// SPDX-License-Identifier: AGPL-3.0-or-later
// Reconciliation/parser coverage adapted from ArcaneSS14/arcane-new#100.

const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { spawnSync } = require("node:child_process");
const { test, mock } = require("node:test");
const yaml = require("js-yaml");
const { main, getChanges, parsePullRequest, readChangelog, github, collectPullRequests } = require("./changelog");
const { getMedia } = require("./media");

mock.method(globalThis, "fetch", () => {
    throw new Error("Unexpected network request; inject a test request instead");
});

const repository = "ArcaneSS14/arcane";
const boundary = "2026-11-29T04:10:25Z";
const snapshot = "f".repeat(40);
const tick = String.fromCharCode(96);
const fence = tick.repeat(3);

function pr(number, overrides = {}) {
    return {
        number,
        merged_at: boundary,
        created_at: new Date(Date.parse("2026-01-01T00:00:00Z") + number * 1000).toISOString(),
        updated_at: boundary,
        merge_commit_sha: number.toString(16).padStart(40, "0"),
        html_url: "https://github.com/" + repository + "/pull/" + number,
        user: { login: "fallback-author" },
        base: { ref: "master", repo: { full_name: repository } },
        body: ":cl: Author\n- fix: A player-visible fix.\n",
        ...overrides,
    };
}

function environment(context, values) {
    const previous = Object.fromEntries(Object.keys(values).map(key => [key, process.env[key]]));
    const set = settings => {
        for (const [key, value] of Object.entries(settings)) {
            if (value === undefined) delete process.env[key];
            else process.env[key] = value;
        }
    };
    set(values);
    context.after(() => set(previous));
}

function fixture(context, data = { Name: "Arcane", Order: -2, Entries: [] }) {
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), "arcane-changelog-"));
    context.after(() => fs.rmSync(directory, { recursive: true, force: true }));
    environment(context, { GITHUB_STEP_SUMMARY: undefined, CHANGELOG_BASE_BRANCH: "master", CHANGELOG_BRANCH: undefined });
    context.mock.method(console, "log", () => {});
    context.mock.method(console, "error", () => {});
    const file = path.join(directory, "Changelog.yml");
    fs.writeFileSync(file, yaml.dump(data));
    return { directory, file, options: { repository, file, reconcile: true } };
}

function ok(data) {
    return { ok: true, status: 200, json: async () => structuredClone(data) };
}

test("only the CL block is parsed; authors, aliases, continuation text and media are preserved", () => {
    const body = [
        "- add: An example before the header.",
        "## Медиа",
        "https://example.com/preview.webm",
        "## Описание",
        ":cl: Автор / Name",
        "add: New content.",
        "- FIX: Fixed content.",
        "  A continued description.",
        "* bugfix: Another fix.",
        "- bug: A third fix.",
        "- FEATURE: Another addition.",
        "## Automated summary",
        "- remove: This belongs to a different section.",
    ].join("\r\n");
    const entry = parsePullRequest(pr(1, { body }), repository);
    assert.equal(entry.author, "Автор / Name");
    assert.equal(entry.time, "2026-11-29T04:10:25.0000000+00:00");
    assert.equal(entry.prNumber, 1);
    assert.deepEqual(entry.changes, [
        { type: "Add", message: "New content." },
        { type: "Fix", message: "Fixed content.\nA continued description." },
        { type: "Fix", message: "Another fix." },
        { type: "Fix", message: "A third fix." },
        { type: "Add", message: "Another addition." },
    ]);
    assert.deepEqual(entry.media, ["https://example.com/preview.webm"]);
    assert.equal(parsePullRequest(pr(2, { body: ":cl:\n- tweak: A real change." }), repository).author, "fallback-author");
});

test("hidden, fenced, indented and inline-code CL headers never publish example entries", () => {
    const bodies = [
        null,
        "<!--\n:cl:\n- add: Hidden\n-->",
        "<!--\n:cl:\n- add: Hidden through EOF",
        "    :cl:\n    - add: Indented example",
        "\t:cl:\n\t- add: Tab-indented example",
        fence + "text\n:cl:\n- add: Fenced example\n" + fence,
        "An inline example " + tick + "starts here\n:cl:\nadd: Hidden example\n" + tick,
    ];
    for (const body of bodies) assert.equal(parsePullRequest(pr(1, { body }), repository), null);
});

test("empty, duplicate and template CLs reject the whole PR; categories are not imported", () => {
    assert.throws(() => parsePullRequest(pr(1, { body: ":cl:" }), repository), /no entries/);
    assert.throws(() => parsePullRequest(pr(1, { body: ":cl: First\n- add: One\n🆑 Second\n- fix: Two" }), repository), /Only one visible/);
    assert.throws(() => getChanges("- add: A real change.\n- add: Added fun!"), /template/);
    assert.throws(() => getChanges("- fix: Исправлено веселье."), /template/);
    assert.throws(() => getChanges("- unknown: Unsupported change."), /Invalid changelog line/);
    assert.throws(() => getChanges("TRAUMA:\n- add: Other journal."), /Invalid changelog line/);
});

test("blank messages reject the whole PR and remain recoverable after correction", async context => {
    for (const type of ["add", "feature", "remove", "tweak", "fix", "bugfix", "bug"])
        assert.throws(() => getChanges("- " + type + ":   "), /must not be empty/);

    const f = fixture(context);
    const before = fs.readFileSync(f.file, "utf8");
    const pull = pr(1, { body: ":cl: Author\n- add: A real change.\n- bug:   " });
    const request = async () => ok([pull]);
    const first = await main({ ...f.options, request });
    assert.deepEqual(first.invalid, [1]);
    assert.equal(first.added, 0);
    assert.equal(fs.readFileSync(f.file, "utf8"), before);

    pull.body = ":cl: Author\n- add: A real change.\n- bug: A corrected message.";
    const second = await main({ ...f.options, request });
    assert.equal(second.added, 1);
    assert.deepEqual(readChangelog(f.file).Entries[0].changes, [
        { type: "Add", message: "A real change." },
        { type: "Fix", message: "A corrected message." },
    ]);
});

test("literal comment delimiters preserve complete CL messages and following entries", () => {
    const examples = [
        ["Show `<!--` as text.", "Show `<!--` as text."],
        ["Show ``<!-- ` example -->`` as text.", "Show ``<!-- ` example -->`` as text."],
        ["Show `begin\n  literal <!--` as text.", "Show `begin\nliteral <!--` as text."],
        ["Show \\<!-- as text.", "Show \\<!-- as text."],
        ["Show \\``<!--` as text.", "Show \\``<!--` as text."],
        ["Show \\```<!-- ` example -->`` as text.", "Show \\```<!-- ` example -->`` as text."],
        ["Show \\``<!--\\` as text.", "Show \\``<!--\\` as text."],
        ["Show \\\\`<!--` as text.", "Show \\\\`<!--` as text."],
    ];
    for (const [message, expected] of examples) {
        const body = "<!-- ` --> <!-- Hidden ` -->\n:cl: Author\n- fix: " + message
            + "\n<!-- A real comment -->\n- add: Second feature.";
        const entry = parsePullRequest(pr(1, { body }), repository);
        assert.deepEqual(entry.changes, [
            { type: "Fix", message: expected },
            { type: "Add", message: "Second feature." },
        ]);
    }
});

test("indented code cannot hide a real CL or consume its backticks; list continuations are preserved", () => {
    for (const [prefix, indentation] of [
        ["", "    "], ["", "\t"],
        ["# Notes\n", "    "], ["   ### Notes\n", "\t"],
        ["- Notes\n\n", "      "], ["10. Notes\n\n", "        "],
        ["- Notes\n  - Nested\n\n", "        "],
    ]) {
        for (const example of ["<!--", "`unclosed example", "`paired example`", ":cl: Example"]) {
            const body = prefix + indentation + example + "\n" + indentation + "more code\n"
                + ":cl: Author\n- fix: Handle `x`.";
            const entry = parsePullRequest(pr(1, { body }), repository);
            assert.equal(entry.author, "Author");
            assert.deepEqual(entry.changes, [{ type: "Fix", message: "Handle `x`." }]);
        }
    }
    const body = "A description.\n\n    <!--\n\n:cl: Author\n- fix: First line.\n\n    Continued `<!--` text.\n- add: Second feature.";
    assert.deepEqual(parsePullRequest(pr(1, { body }), repository).changes, [
        { type: "Fix", message: "First line.\nContinued `<!--` text." },
        { type: "Add", message: "Second feature." },
    ]);
    for (const prefix of ["- Notes\n\n    ", "10. Notes\n\n      ", "- Notes\n  - Nested\n\n      "]) {
        const hidden = prefix + "<!--\n\n:cl: Hidden\n- add: Hidden entry.\n-->";
        assert.equal(parsePullRequest(pr(1, { body: hidden }), repository), null);
    }
});

test("escaped backticks and contextual code survive journal reconciliation and replay", async context => {
    const f = fixture(context);
    const pulls = [
        pr(1, { body: ":cl: Author\n- fix: Show \\``<!--`.\n- add: Second." }),
        pr(2, { body: "- Notes\n\n      <!--\n\n:cl: Author\n- add: Feature." }),
        pr(3, { body: "# Notes\n    <!--\n\n:cl: Author\n- add: Feature." }),
    ];
    const request = async () => ok(pulls);
    const first = await main({ ...f.options, request });
    assert.equal(first.added, 3);
    assert.deepEqual(first.invalid, []);
    assert.deepEqual(first.skipped, []);
    const entries = readChangelog(f.file).Entries;
    assert.deepEqual(entries.map(entry => entry.changes), [
        [{ type: "Fix", message: "Show \\``<!--`." }, { type: "Add", message: "Second." }],
        [{ type: "Add", message: "Feature." }],
        [{ type: "Add", message: "Feature." }],
    ]);
    assert.deepEqual(entries.map(entry => entry.prNumber), [1, 2, 3]);
    const saved = fs.readFileSync(f.file, "utf8");
    const second = await main({ ...f.options, request });
    assert.equal(second.added, 0);
    assert.equal(second.writes, 0);
    assert.equal(fs.readFileSync(f.file, "utf8"), saved);
});

test("unmatched backticks do not hide a CL in another Markdown block", () => {
    for (const separator of ["\n\n", "\n \t\n", "\n## Next section\n", "\n---\n"]) {
        const body = "Description with an unmatched `." + separator + ":cl: Author\n- fix: Handle `x`.";
        const entry = parsePullRequest(pr(1, { body }), repository);
        assert.equal(entry.author, "Author");
        assert.deepEqual(entry.changes, [{ type: "Fix", message: "Handle `x`." }]);
    }
    assert.deepEqual(getMedia("## Media\n- Unmatched `.\n- https://example.org/visible.png\n- `code`"),
        ["https://example.org/visible.png"]);
    assert.deepEqual(getMedia("## Media\n`multiline example\nhttps://example.org/hidden.png`\nhttps://example.org/visible.png"),
        ["https://example.org/visible.png"]);
});

test("comments and fences cannot hide a following real CL or expose hidden media", () => {
    const examples = [
        fence + "html\n<!--\n:cl:\n- add: Example\nhttps://example.org/hidden.png\n" + fence,
        "<!--\n" + fence + "\n:cl:\n- add: Example\nhttps://example.org/hidden.png\n-->",
        "    :cl:\n    - add: Indented example",
    ];
    for (const example of examples) {
        const body = "## Media\n" + example + "\n\n## Media\nhttps://example.org/visible.png\n"
            + "   :cl: Author\n- add: Visible change\n  Preserved continuation\n<!-- hidden through EOF\n- fix: Hidden";
        const entry = parsePullRequest(pr(1, { body }), repository);
        assert.deepEqual(entry.changes, [{ type: "Add", message: "Visible change\nPreserved continuation" }]);
        assert.deepEqual(entry.media, ["https://example.org/visible.png"]);
    }
});

test("media ignores hidden and code examples, deduplicates links and respects section boundaries", () => {
    const body = [
        "## Media",
        "![Image](https://example.org/image.png)",
        "<!-- https://example.org/comment.png -->",
        fence, "https://example.org/fenced.png", fence,
        "Example: " + tick + "https://example.org/inline.png" + tick,
        "Example: " + tick.repeat(2) + "https://example.org/inline2.png with " + tick + " inside" + tick.repeat(2),
        "Example: \\``https://example.org/escaped-inline.png`",
        "Multiline: " + tick + "example\nhttps://example.org/inline3.png" + tick,
        "    https://example.org/indented.png",
        "\thttps://example.org/tab-indented.png",
        "### Видео",
        "[Video](https://example.org/video.mp4?a=1&amp;b=2)",
        "https://user:password@example.org/private.png",
        "https://example.org/image.png",
        "## Описание",
        "https://example.org/not-media.png",
    ].join("\n");
    assert.deepEqual(getMedia(body), ["https://example.org/image.png", "https://example.org/video.mp4?a=1&b=2"]);
    assert.deepEqual(getMedia(null), []);
});

test("existing entries deduplicate by PR number or URL and retain metadata and original values", async context => {
    const data = {
        Name: "Existing name", Order: -3, Custom: { value: true },
        Entries: [
            { id: 8, prNumber: 1, author: "Original", time: boundary, changes: [], media: ["https://example.com/old.png"] },
            { id: 12, url: pr(2).html_url.toUpperCase() + "/", time: boundary, changes: [] },
        ],
    };
    const f = fixture(context, data);
    const prs = [pr(3), pr(1), pr(2), pr(3)];
    const first = await main({ ...f.options, request: async () => ok(prs) });
    assert.equal(first.added, 1);
    assert.equal(first.migrated, 2);
    const saved = readChangelog(f.file);
    assert.deepEqual(saved.Entries.slice(0, 2).map((entry, index) =>
        Object.fromEntries(Object.keys(data.Entries[index]).map(key => [key, entry[key]]))), data.Entries);
    assert.deepEqual(saved.Custom, data.Custom);
    assert.equal(saved.Name, data.Name);
    assert.equal(saved.Order, data.Order);
    assert.deepEqual(saved.Entries.map(entry => [entry.id, entry.prNumber]), [[8, 1], [12, 2], [13, 3]]);
    const beforeReplay = fs.readFileSync(f.file, "utf8");
    const second = await main({ ...f.options, request: async () => ok(prs) });
    assert.equal(second.added, 0);
    assert.equal(second.migrated, 0);
    assert.equal(second.writes, 0);
    assert.equal(fs.readFileSync(f.file, "utf8"), beforeReplay);
});

test("legacy identity migration preserves the former author fallback and survives later PR edits", async context => {
    const legacy = { id: 18, author: "old-login", time: boundary,
        changes: [{ type: "Add", message: "A historical change." }], media: ["https://example.org/old.png"] };
    const f = fixture(context, { Name: "Arcane", Order: -2, Entries: [legacy] });
    const historical = pr(190, { user: { login: "old-login" }, body: ":cl: /home/author\n- add: A historical change.  \n" });
    // Another PR may merge in the same second; a proven match must not suppress a different change.
    const distinct = pr(191, { body: ":cl: Other\n- fix: A different change." });
    const first = await main({ ...f.options, request: async () => ok([distinct, historical]) });
    assert.equal(first.added, 1);
    assert.equal(first.migrated, 1);
    const saved = readChangelog(f.file);
    assert.deepEqual(saved.Entries[0], { ...legacy, prNumber: 190, url: historical.html_url });
    assert.deepEqual(saved.Entries.map(entry => [entry.id, entry.prNumber]), [[18, 190], [19, 191]]);
    historical.body = ":cl: New author\n- remove: A later rewrite.";
    const beforeReplay = fs.readFileSync(f.file, "utf8");
    const second = await main({ ...f.options, request: async () => ok([historical, distinct]) });
    assert.equal(second.added, 0);
    assert.equal(second.migrated, 0);
    assert.equal(fs.readFileSync(f.file, "utf8"), beforeReplay);
});

test("ambiguous legacy matches fail without changing the journal", async context => {
    const f = fixture(context, { Name: "Arcane", Entries: [
        { id: 1, author: "Author", time: boundary, changes: [{ type: "Fix", message: "A player-visible fix." }] },
    ] });
    const before = fs.readFileSync(f.file, "utf8");
    await assert.rejects(main({ ...f.options, request: async () => ok([pr(1), pr(2)]) }), /Ambiguous legacy/);
    assert.equal(fs.readFileSync(f.file, "utf8"), before);
});

test("a legacy timestamp collision with changed content is not guessed or appended as a duplicate", async context => {
    const f = fixture(context, { Name: "Arcane", Entries: [
        { id: 1, author: "Author", time: boundary, changes: [{ type: "Fix", message: "Original text." }] },
    ] });
    const before = fs.readFileSync(f.file, "utf8");
    await assert.rejects(main({ ...f.options, request: async () => ok([pr(1)]) }), /refusing to append a possible duplicate/);
    assert.equal(fs.readFileSync(f.file, "utf8"), before);
});

test("old missing or later-corrected CLs are recovered after newer merges without changing existing entries", async context => {
    const f = fixture(context);
    const recent = pr(50, { merged_at: "2026-12-10T00:00:00Z" });
    const old = pr(1, { merged_at: "2026-11-01T00:00:00Z", body: "<!-- :cl:\n- add: Hidden -->" });
    const invalid = pr(2, { merged_at: "2026-11-02T00:00:00Z", body: ":cl:\n- add: Added fun!" });
    const request = async () => ok([recent, old, invalid]);
    const first = await main({ ...f.options, request });
    assert.equal(first.added, 1);
    assert.deepEqual(first.invalid, [2]);
    assert.deepEqual(first.skipped.map(item => item.number), [1, 2]);
    const originalRecent = readChangelog(f.file).Entries[0];
    old.body = ":cl: Recovered\n- fix: A corrected old entry.";
    invalid.body = ":cl: Recovered\n- tweak: Actual change.";
    recent.body = ":cl: Changed\n- add: This must not replace the published entry.";
    const second = await main({ ...f.options, request });
    assert.equal(second.added, 2);
    const entries = readChangelog(f.file).Entries;
    assert.deepEqual(entries[0], originalRecent);
    assert.deepEqual(entries.map(entry => [entry.id, entry.prNumber]), [[1, 50], [2, 1], [3, 2]]);
    assert.equal((await main({ ...f.options, request })).writes, 0);
});

test("only merged PRs in the configured base repository and branch produce entries", async context => {
    const f = fixture(context);
    const prs = [
        pr(1, { merged_at: null }),
        pr(2, { base: { ref: "testing", repo: { full_name: repository } } }),
        pr(3, { base: { ref: "master", repo: { full_name: "another/repository" } } }),
        pr(4, { body: "<!-- :cl:\n- add: Example -->\n- fix: No published header." }),
        pr(5),
    ];
    const result = await main({ ...f.options, request: async () => ok(prs) });
    assert.equal(result.added, 1);
    assert.deepEqual(readChangelog(f.file).Entries.map(entry => entry.prNumber), [5]);
    assert.deepEqual(result.skipped.map(item => item.number), [4]);
});

test("full discovery has no Search cap and does not reorder pages when an old PR is updated", async () => {
    const pulls = Array.from({ length: 1001 }, (_, index) => pr(index + 1));
    const calls = [];
    const result = await collectPullRequests(repository, { reconcile: true, request: async uri => {
        const params = new URL(uri).searchParams;
        const page = Number(params.get("page"));
        calls.push(Object.fromEntries(params));
        if (page === 2) pulls[150].updated_at = "2027-01-01T00:00:00Z";
        const order = params.get("sort") === "created" ? "created_at" : "updated_at";
        const direction = params.get("direction") === "asc" ? 1 : -1;
        const sorted = [...pulls].sort((a, b) => direction * (Date.parse(a[order]) - Date.parse(b[order])));
        return ok(sorted.slice((page - 1) * 100, page * 100));
    } });
    assert.equal(new Set(result.map(item => item.number)).size, 1001);
    assert.equal(calls.length, 11);
    assert.ok(calls.every(call => call.state === "all" && call.sort === "created" && call.direction === "asc"));
    assert.ok(result.some(item => item.number === 151));
});

test("a failed later API page leaves the complete journal unchanged", async context => {
    const f = fixture(context);
    const before = fs.readFileSync(f.file, "utf8");
    let failures = 0;
    const request = async uri => {
        if (new URL(uri).searchParams.get("page") === "1")
            return ok(Array.from({ length: 100 }, (_, index) => pr(index + 1)));
        failures++;
        return { ok: false, status: 503, headers: new Headers() };
    };
    await assert.rejects(main({ ...f.options, request, sleep: async () => {} }), /HTTP 503/);
    assert.equal(failures, 4);
    assert.equal(fs.readFileSync(f.file, "utf8"), before);
});

test("a failed ancestry read saves neither collected entries nor legacy identity migrations", async context => {
    const f = fixture(context, { Name: "Arcane", Entries: [
        { id: 5, author: "Original", time: boundary, changes: [], url: pr(1).html_url },
    ] });
    const before = fs.readFileSync(f.file, "utf8");
    const requests = [];
    const request = async uri => {
        requests.push(uri);
        if (uri.includes("/pulls?")) return ok([pr(1), pr(2), pr(3)]);
        if (uri.includes(pr(2).merge_commit_sha + "...")) return ok({ status: "ahead" });
        return { ok: false, status: 503, headers: new Headers() };
    };
    await assert.rejects(main({ ...f.options, snapshot, request, sleep: async () => {} }), /HTTP 503/);
    assert.equal(requests.filter(uri => uri.includes(pr(3).merge_commit_sha + "...")).length, 4);
    assert.equal(fs.readFileSync(f.file, "utf8"), before);
});

test("snapshot reconciliation includes only ancestor merges and can recover a future merge later", async context => {
    const f = fixture(context);
    let includeFuture = false;
    const states = new Map([[pr(1).merge_commit_sha, "ahead"], [pr(2).merge_commit_sha, "identical"],
        [pr(3).merge_commit_sha, "behind"], [pr(4).merge_commit_sha, "diverged"]]);
    const request = async uri => {
        if (uri.includes("/pulls?")) return ok([pr(1), pr(2), pr(3), pr(4)]);
        const sha = uri.split("/compare/")[1].split("...")[0];
        return ok({ status: includeFuture ? "ahead" : states.get(sha) });
    };
    const first = await main({ ...f.options, snapshot, request });
    assert.equal(first.added, 2);
    assert.deepEqual(readChangelog(f.file).Entries.map(entry => entry.prNumber), [1, 2]);
    assert.deepEqual(first.skipped.map(item => item.number), [3, 4]);
    includeFuture = true;
    const second = await main({ ...f.options, snapshot, request });
    assert.equal(second.added, 2);
    assert.deepEqual(readChangelog(f.file).Entries.map(entry => [entry.id, entry.prNumber]), [[1, 1], [2, 2], [3, 3], [4, 4]]);
});

test("GitHub GET retries transient failures with a timeout and a bounded retry delay", async () => {
    let calls = 0;
    const waits = [];
    const result = await github("/test", {
        sleep: async ms => waits.push(ms),
        request: async (_uri, options) => {
            assert.ok(options.signal instanceof AbortSignal);
            calls++;
            if (calls === 1) throw new Error("Connection reset");
            if (calls === 2) return { ok: false, status: 429, headers: new Headers({ "retry-after": "0.2" }) };
            return ok({ recovered: true });
        },
    });
    assert.deepEqual(result, { recovered: true });
    assert.equal(calls, 3);
    assert.deepEqual(waits, [500, 200]);
});

test("truncated successful JSON is retried and an exhausted body-read failure rejects", async () => {
    let calls = 0;
    const first = await github("/test", { sleep: async () => {}, request: async () => ({
        ok: true, json: async () => {
            if (++calls < 2) throw new SyntaxError("Truncated JSON");
            return [pr(1)];
        },
    }) });
    assert.equal(first.length, 1);
    assert.equal(calls, 2);
    calls = 0;
    await assert.rejects(github("/test", { sleep: async () => {}, request: async () => ({
        ok: true, json: async () => { calls++; throw new SyntaxError("Truncated JSON"); },
    }) }), /incomplete JSON.*four attempts/);
    assert.equal(calls, 4);
});

test("permanent API errors and retry delays beyond the budget fail without waiting", async () => {
    let calls = 0;
    const sleep = async () => { throw new Error("Must not wait"); };
    await assert.rejects(github("/test", { sleep, request: async () => {
        calls++;
        return { ok: false, status: 401, headers: new Headers() };
    } }), /HTTP 401/);
    assert.equal(calls, 1);
    await assert.rejects(github("/test", { sleep, request: async () =>
        ({ ok: false, status: 429, headers: new Headers({ "retry-after": "120" }) }) }), /retry budget/);
});

test("malformed API records and comparisons fail without writing a partial journal", async context => {
    const f = fixture(context);
    const before = fs.readFileSync(f.file, "utf8");
    await assert.rejects(main({ ...f.options, request: async () => ok([pr(1), {}]) }), /Invalid pull request record/);
    await assert.rejects(main({ ...f.options, snapshot, request: async uri =>
        ok(uri.includes("/pulls?") ? [pr(1)] : {}) }), /invalid commit comparison/);
    assert.equal(fs.readFileSync(f.file, "utf8"), before);
});

test("skipped CLs are reported in the job summary without publishing empty or partial entries", async context => {
    const f = fixture(context);
    const summary = path.join(f.directory, "summary.md");
    environment(context, { GITHUB_STEP_SUMMARY: summary });
    const prs = [pr(1, { body: null }), pr(2, { body: "<!-- :cl:\n- add: Hidden -->" }),
        pr(3, { body: ":cl:" }), pr(4, { body: ":cl: First\n- add: One\n:cl: Second\n- fix: Two" }), pr(5)];
    const result = await main({ ...f.options, request: async () => ok(prs) });
    assert.equal(result.added, 1);
    assert.deepEqual(result.invalid, [3, 4]);
    assert.deepEqual(result.skipped.map(item => item.number), [1, 2, 3, 4]);
    assert.deepEqual(readChangelog(f.file).Entries.map(entry => entry.prNumber), [5]);
    const report = fs.readFileSync(summary, "utf8");
    assert.match(report, /pull\/1/);
    assert.match(report, /закомментирован/);
    assert.match(report, /Некорректный/);
});

test("the configured PR base branch is independent of the branch storing the journal", async context => {
    const f = fixture(context);
    environment(context, { CHANGELOG_BASE_BRANCH: "gameplay", CHANGELOG_BRANCH: "changelog-storage" });
    await main({ ...f.options, request: async () => ok([
        pr(1, { base: { ref: "gameplay", repo: { full_name: repository } } }),
        pr(2, { base: { ref: "changelog-storage", repo: { full_name: repository } } }),
    ]) });
    assert.deepEqual(readChangelog(f.file).Entries.map(entry => entry.prNumber), [1]);
});

test("offline dry-run and the compatible batch command share the real CLI and are replay-safe", context => {
    const f = fixture(context);
    const input = path.join(f.directory, "pulls.json");
    fs.writeFileSync(input, JSON.stringify([pr(1)]));
    const before = fs.readFileSync(f.file, "utf8");
    const env = { ...process.env, GITHUB_REPOSITORY: repository, GITHUB_API_URL: "http://127.0.0.1:1" };
    const run = (script, extra) => spawnSync(process.execPath, [path.join(__dirname, script),
        "--input", input, "--file", f.file, ...extra], { env, encoding: "utf8", timeout: 10000 });
    const dryRun = run("changelog.js", ["--reconcile", "--dry-run"]);
    assert.equal(dryRun.status, 0, dryRun.stderr);
    assert.match(dryRun.stdout, /planned 1 entries/);
    assert.equal(fs.readFileSync(f.file, "utf8"), before);
    const first = run("batch_changelog.js", []);
    assert.equal(first.status, 0, first.stderr);
    assert.equal(readChangelog(f.file).Entries.length, 1);
    const saved = fs.readFileSync(f.file, "utf8");
    const repeated = run("batch_changelog.js", []);
    assert.equal(repeated.status, 0, repeated.stderr);
    assert.match(repeated.stdout, /wrote 0 journals/);
    assert.equal(fs.readFileSync(f.file, "utf8"), saved);
});
