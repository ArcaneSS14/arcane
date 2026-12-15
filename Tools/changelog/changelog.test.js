/* SPDX-License-Identifier: AGPL-3.0-or-later */

const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const test = require("node:test");
const { appendChangelog, main, readChangelog } = require("./changelog");

test("nightly collection only appends eligible new entries, preserving exact history on repeat", async () => {
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), "arcane-changelog-"));
    try {
        const file = path.join(directory, "ArcaneChangelog.yml");
        const history = "Name: Arcane\nOrder: -2\nEntries:\n- id: 8\n  prNumber: 8\n  author: Test\n  changes: []\n";
        fs.writeFileSync(file, history);
        const snapshot = "f".repeat(40);
        const repo = "ArcaneSS14/arcane";
        const pr = (number, fields = {}) => ({
            number, body: ":cl:\n- fix: Исправление", user: { login: "contributor" },
            merged_at: "2026-12-15T00:00:00Z", merge_commit_sha: String(number).repeat(40),
            base: { ref: "master", repo: { full_name: repo } }, ...fields,
        });
        const list = [pr(8, { body: ":cl:\n- fix: Старая запись не должна поменяться" }), pr(2),
            pr(3, { merged_at: null }), pr(4, { base: { ref: "elsewhere", repo: { full_name: repo } } }),
            pr(5, { body: "<!--\n:cl:\n- fix: Hidden\n-->" }), pr(6), pr(7, { body: ":cl:\n- fix:" })];
        const request = async (url) => {
            if (url.includes("/pulls?")) return { ok: true, json: async () => list };
            const old = url.split("/compare/")[1].split("...")[0];
            return { ok: true, json: async () => ({ status: old === "6".repeat(40) ? "behind" : "ahead" }) };
        };
        const options = { repository: repo, file, snapshot, request };
        const preview = await main({ ...options, dryRun: true });
        assert.deepEqual(preview.added.map(entry => entry.prNumber), [2]);
        assert.equal(fs.readFileSync(file, "utf8"), history);
        await main(options);
        const appended = fs.readFileSync(file, "utf8");
        assert.ok(appended.startsWith(history));
        assert.deepEqual(readChangelog(file).data.Entries.map(({ id, prNumber }) => [id, prNumber]), [[8, 8], [9, 2]]);
        assert.equal((await main(options)).added.length, 0);
        assert.equal(fs.readFileSync(file, "utf8"), appended);
        await assert.rejects(main({ ...options, request: async () => ({ ok: false, status: 404 }) }), /HTTP 404/);
        assert.equal(fs.readFileSync(file, "utf8"), appended);
    } finally {
        fs.rmSync(directory, { recursive: true, force: true });
    }
});

test("append retains the indentation and later keys without rewriting the existing text", () => {
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), "arcane-changelog-"));
    try {
        const file = path.join(directory, "ArcaneChangelog.yml");
        for (const [indent, newline] of [["", "\n"], ["  ", "\n"], ["  ", "\r\n"]]) {
            const prefix = ["Name: Arcane", "Entries:", indent + "- id: 8", indent + "  changes: []", ""].join(newline);
            const suffix = "Order: -2" + newline;
            fs.writeFileSync(file, prefix + suffix);
            appendChangelog(file, readChangelog(file), [{ id: 9, changes: [] }]);
            const added = [indent + "- id: 9", indent + "  changes: []", ""].join(newline);
            assert.equal(fs.readFileSync(file, "utf8"), prefix + added + suffix);
        }
    } finally {
        fs.rmSync(directory, { recursive: true, force: true });
    }
});
