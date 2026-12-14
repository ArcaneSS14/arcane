// SPDX-License-Identifier: AGPL-3.0-or-later

const { runCli } = require("./changelog");

// Retain the former batch command; every reconciliation now scans the complete history.
if (require.main === module) {
    Promise.resolve().then(() => runCli(process.argv.slice(2), { reconcile: true })).catch(error => {
        console.error("Fatal error:", error.message || error);
        process.exitCode = 1;
    });
}
