// Adapted from ArcaneSS14/arcane-new#100 at 84d8d88e07bafba5f03a78ea95d71ad09bb0c6ed.
function inlineCodeEndings(body) {
    const endings = new Map();
    const lengths = new Map();
    const lines = body.split("\n");
    let offset = body.length + 1;
    // Code spans may cross soft line breaks, but not paragraph or other block boundaries.
    for (let i = lines.length - 1; i >= 0; i--) {
        const line = lines[i];
        offset -= line.length + 1;
        const standalone = !line.trim() || /^ {0,3}(?:#{1,6}(?:[ \t]+|$)|`{3,}|~{3,}|[=-]+[ \t]*$|(?:_[ \t]*){3,}$|(?:\*[ \t]*){3,}$)/.test(line);
        if (standalone) lengths.clear();
        const runs = [...line.matchAll(/`+/g)];
        for (let j = runs.length - 1; j >= 0; j--) {
            const run = runs[j];
            const start = offset + run.index;
            const escaped = isEscaped(body, start) ? 1 : 0;
            // Escapes consume one opening backtick; inside code, closing runs remain whole.
            endings.set(start + escaped, lengths.get(run[0].length - escaped));
            lengths.set(run[0].length, start + run[0].length);
        }
        if (standalone || /^ {0,3}(?:>|(?:[-+*]|\d+[.)])[ \t]+)/.test(line)) lengths.clear();
    }
    return endings;
}

function isEscaped(body, index) {
    let slashes = 0;
    for (let i = index - 1; i >= 0 && body[i] === "\\"; i--) slashes++;
    return slashes % 2 !== 0;
}

function columnWidth(prefix) {
    let columns = 0;
    for (const character of prefix) columns += character === "\t" ? 4 - columns % 4 : 1;
    return columns;
}

function visibleMarkdown(body) {
    const source = (body || "").replace(/\r\n/g, "\n");
    const codeEndings = inlineCodeEndings(source);
    let fence = null;
    let comment = false;
    let codeEnd = 0;
    let offset = 0;
    let afterBlock = true;
    const listIndents = [0];
    let indentedCode = 0;
    return source.split("\n").map(line => {
        const lineOffset = offset;
        offset += line.length + 1;
        const marker = /^ {0,3}(`{3,}|~{3,})(.*)$/.exec(line);
        if (fence !== null) {
            if (marker && marker[1][0] === fence[0] && marker[1].length >= fence.length && !marker[2].trim()) {
                fence = null;
                afterBlock = true;
            }
            return "";
        }
        if (!comment) {
            const indentation = columnWidth(/^[ \t]*/.exec(line)[0]);
            if (indentedCode) {
                if (!line.trim() || indentation >= indentedCode) return "";
                indentedCode = 0;
            }
            if (line.trim() && (afterBlock || /^[ \t]*(?:#{1,6}(?:[ \t]+|$)|>|(?:[-+*]|\d+[.)])[ \t]+)/.test(line))) {
                while (indentation < listIndents.at(-1)) listIndents.pop();
            }
            // Code needs four columns beyond the current item; shallower continuations stay visible.
            const codeIndent = listIndents.at(-1) + 4;
            if (afterBlock && indentation >= codeIndent) {
                indentedCode = codeIndent;
                return "";
            }
        }
        // Fences in comments and comment examples in fences cannot change the other state.
        if (!comment && marker && (marker[1][0] !== "`" || !marker[2].includes("`"))) {
            fence = marker[1];
            return "";
        }
        let visible = "";
        let cursor = 0;
        const tokens = /<!--|`+/g;
        while (cursor < line.length) {
            if (comment) {
                const end = line.indexOf("-->", cursor);
                if (end < 0) break;
                comment = false;
                cursor = end + 3;
            } else if (lineOffset + cursor < codeEnd) {
                const end = Math.min(line.length, codeEnd - lineOffset);
                visible += line.slice(cursor, end);
                cursor = end;
            } else {
                tokens.lastIndex = cursor;
                const token = tokens.exec(line);
                if (!token) {
                    visible += line.slice(cursor);
                    break;
                }
                visible += line.slice(cursor, token.index);
                const start = lineOffset + token.index;
                const escaped = isEscaped(source, start);
                cursor = token.index + (escaped ? 1 : token[0].length);
                if (token[0] === "<!--" && !escaped) {
                    comment = true;
                } else {
                    visible += escaped ? token[0][0] : token[0];
                    const end = codeEndings.get(start);
                    if (end !== undefined && !escaped) codeEnd = end;
                }
            }
        }
        const item = /^([ \t]*)(?:[-+*]|\d{1,9}[.)])[ \t]+/.exec(visible);
        if (item && columnWidth(item[1]) < listIndents.at(-1) + 4) listIndents.push(columnWidth(item[0]));
        afterBlock = !visible.trim() || /^ {0,3}#{1,6}(?:[ \t]+|$)/.test(visible);
        return visible;
    }).join("\n");
}

function withoutInlineCode(body) {
    const endings = inlineCodeEndings(body);
    const visible = [];
    let cursor = 0;
    for (const run of body.matchAll(/`+/g)) {
        if (run.index < cursor) continue;
        const start = run.index + (isEscaped(body, run.index) ? 1 : 0);
        const end = endings.get(start);
        if (end === undefined) continue;
        visible.push(body.slice(cursor, start), body.slice(start, end).replace(/[^\n]/g, " "));
        cursor = end;
    }
    visible.push(body.slice(cursor));
    return visible.join("");
}

function getMedia(body) {
    const lines = withoutInlineCode(visibleMarkdown(body)).split("\n");
    const urls = new Set();
    let section = 0;
    for (const line of lines) {
        if (/^(?: {4}|\t)/.test(line)) continue;
        const heading = /^ {0,3}(#{1,6})\s+(.+?)\s*#*\s*$/.exec(line);
        if (heading) {
            if (heading[1].length <= section) section = 0;
            if (/^(Медиа|Media)$/i.test(heading[2])) section = heading[1].length;
        }
        if (/^\s*(?::cl:|🆑|\*\*Изменения\*\*)/i.test(line)) section = 0;
        if (!section) continue;
        for (const match of line.matchAll(/https?:\/\/[^\s<>"'`]+/gi)) {
            let candidate = match[0].replace(/&amp;/gi, "&").replace(/[.,;!]+$/, "");
            for (const [open, close] of [["(", ")"], ["[", "]"]]) {
                const excess = candidate.split(close).length - candidate.split(open).length;
                let end = candidate.length;
                while (candidate.length - end < excess && candidate[end - 1] === close) end--;
                candidate = candidate.slice(0, end);
            }
            try {
                const url = new URL(candidate);
                if (url.hostname && !url.username && !url.password) urls.add(url.href);
            } catch { /* Ignore malformed links in user-authored Markdown. */ }
        }
    }
    return [...urls];
}

module.exports = { getMedia, visibleMarkdown, withoutInlineCode };
