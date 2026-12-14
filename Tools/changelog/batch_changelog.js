// SPDX-License-Identifier: AGPL-3.0-or-later

const axios = require("axios");
const { appendPullRequests, changelogPath, readChangelog, writeChangelog } = require("./changelog");

function getStartDate(data, configuredStart) {
    if (configuredStart) {
        const start = Date.parse(configuredStart);
        if (!Number.isFinite(start)) throw new Error("START_DATE must be an ISO date or timestamp");
        return new Date(start);
    }

    const times = data.Entries.map(entry => Date.parse(entry.time));
    if (times.some(time => !Number.isFinite(time))) throw new Error("Invalid changelog entry time");
    return new Date(Math.max(0, ...times));
}

async function getMergedPRs(repository, branch, since, client = axios) {
    const prs = [];
    for (let page = 1; ; page++) {
        const response = await client.get(`https://api.github.com/repos/${repository}/pulls`, {
            params: { state: "closed", base: branch, sort: "updated", direction: "desc", per_page: 100, page },
            timeout: 30000,
        });
        if (!Array.isArray(response.data)) throw new Error("Invalid pull request list from GitHub");
        for (const pr of response.data) {
            if (pr.merged_at && Date.parse(pr.merged_at) >= since.getTime()) prs.push(pr);
        }

        // updated_at cannot precede merged_at. Older pages cannot contain a merge
        // in this interval; unlike Search, this endpoint has no 1000-result cap.
        const last = response.data.at(-1);
        if (response.data.length < 100 || Date.parse(last.updated_at) < since.getTime()) return prs;
    }
}

async function main() {
    const repository = process.env.GITHUB_REPOSITORY;
    if (!repository) throw new Error("GITHUB_REPOSITORY is required");
    const branch = process.env.CHANGELOG_BRANCH || "master";
    const filePath = changelogPath();
    const data = readChangelog(filePath);
    const since = getStartDate(data, process.env.START_DATE);
    console.log(`Looking for merged PRs in ${repository}:${branch} since ${since.toISOString()}`);

    // Finish all reads before changing the file so an API failure cannot consume
    // part of the backlog and advance the next run's starting timestamp past it.
    const prs = await getMergedPRs(repository, branch, since);
    const entries = appendPullRequests(data, prs, repository, branch);
    if (!entries.length) {
        console.log("No missing changelog entries found");
        return;
    }

    writeChangelog(filePath, data);
    console.log(`Appended ${entries.length} entries to ${filePath}`);
}

module.exports = { getStartDate, getMergedPRs };

if (require.main === module) {
    main().catch((err) => {
        console.error("Fatal error:", err.message || err);
        process.exitCode = 1;
    });
}
