import { markdownTableAlignment as tableAlignment, parseMarkdownTableRow } from './editor-markdown-table-model.js';
import { isChartFence, renderChartBlocks } from './markdown-chart-renderer.js';

const mermaidCache = new Map();
let diagramRenderer = 'mermaid';
let diagramTheme = 'Dark';
let diagramRevision = 0;
let diagramFontKey = '';
let strictDiagrams = false;
const diagramDependencies = new Map();

function configureDiagramRenderer(usePele, theme = 'Dark', fontFamily = '', fontSize = 0, strict = false) {
    const renderer = usePele ? 'pele' : 'mermaid';
    const fontKey = JSON.stringify([fontFamily, fontSize]);
    if (diagramRenderer === renderer && diagramTheme === theme && diagramFontKey === fontKey && strictDiagrams === strict) return;
    diagramRenderer = renderer;
    diagramTheme = theme;
    diagramFontKey = fontKey;
    strictDiagrams = strict;
    diagramRevision++;
    initializeMermaid(theme);
}

function ensureDiagramRenderer(renderer = diagramRenderer) {
    if (diagramDependencies.has(renderer)) return diagramDependencies.get(renderer);
    const dependency = renderer === 'pele'
        ? import('./pele/pele.js')
        : new Promise((resolve, reject) => {
            if (typeof mermaid !== 'undefined') {
                initializeMermaid();
                resolve(mermaid);
                return;
            }
            const script = document.createElement('script');
            script.src = new URL('./mermaid/mermaid.min.js', import.meta.url).href;
            script.addEventListener('load', () => {
                initializeMermaid();
                resolve(mermaid);
            }, { once: true });
            script.addEventListener('error', () => {
                script.remove();
                reject(new Error('Failed to load Mermaid'));
            }, { once: true });
            document.head.appendChild(script);
        });
    const pending = dependency.catch(error => {
        diagramDependencies.delete(renderer);
        throw error;
    });
    diagramDependencies.set(renderer, pending);
    return pending;
}
const DEFAULT_MAX_MERGED_PARAGRAPH_LINES = 12;
const LATEX_ENVIRONMENT_ALIASES = new Map([
    ['displaymath', ''],
    ['math', ''],
    ['subequations', ''],
    ['eqnarray', 'aligned'],
    ['eqnarray*', 'aligned'],
    ['flalign', 'aligned'],
    ['flalign*', 'aligned'],
    ['multline', 'gathered'],
    ['multline*', 'gathered']
]);

function maxMergedParagraphLines(options = {}) {
    const value = Number(options.maxMergedParagraphLines ?? DEFAULT_MAX_MERGED_PARAGRAPH_LINES);
    return Number.isFinite(value) && value > 0 ? Math.floor(value) : DEFAULT_MAX_MERGED_PARAGRAPH_LINES;
}

function escapeHtml(value) {
    return String(value ?? '')
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#039;');
}

function escapeAttribute(value) {
    return String(value ?? '')
        .replace(/&/g, '&amp;')
        .replace(/"/g, '&quot;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;');
}

// Match whole delimiter runs and skip underscores inside Unicode words.
const underscoreEmphasis = /(?<![\p{L}\p{M}\p{N}_])(_{1,3})(?!_)(\S[\s\S]*?)(?<![\s_])\1(?![\p{L}\p{M}\p{N}_])/gu;
const underscoreAt = new RegExp(underscoreEmphasis.source, 'uy');

export function matchUnderscoreEmphasis(text, index) {
    underscoreAt.lastIndex = index;
    return underscoreAt.exec(text);
}

// GitHub-style heading anchors keep table-of-contents links addressable even
// though the preview virtualizes rows; preview.html reuses this to map a
// fragment back to the source line that renders it.
function markdownHeadingId(text) {
    const plain = String(text ?? '')
        .replace(/!\[([^\]]*)\]\([^)]*\)/g, '$1')
        .replace(/\[([^\]]*)\]\([^)]*\)/g, '$1')
        .replace(/`+([^`]*)`+/g, '$1')
        .replace(/<[^>]*>/g, '')
        .replace(/(\*\*|__|==|~~)/g, '')
        .replace(/[*_~]/g, '');
    return plain
        .trim()
        .toLowerCase()
        .replace(/[^\p{L}\p{N}\p{M}\s_-]/gu, '')
        .trim()
        .replace(/\s+/g, '-');
}

function stripLatexCommentLine(line) {
    const text = String(line ?? '');
    for (let i = 0; i < text.length; i++) {
        if (text[i] !== '%') continue;
        let slashCount = 0;
        for (let j = i - 1; j >= 0 && text[j] === '\\'; j--) {
            slashCount++;
        }
        if (slashCount % 2 === 0) {
            return text.slice(0, i);
        }
    }
    return text;
}

function stripLatexComments(text) {
    return String(text ?? '')
        .replace(/\r\n/g, '\n')
        .replace(/\r/g, '\n')
        .split('\n')
        .map(stripLatexCommentLine)
        .join('\n');
}

function normalizeLatexEnvironmentAliases(text) {
    return String(text ?? '').replace(/\\(begin|end)\{([^}]+)\}/g, (match, kind, rawName) => {
        const alias = LATEX_ENVIRONMENT_ALIASES.get(String(rawName || '').toLowerCase());
        if (alias === undefined) return match;
        return alias ? `\\${kind}{${alias}}` : '';
    });
}

function cleanupLatex(text) {
    return normalizeLatexEnvironmentAliases(stripLatexComments(text))
        .replace(/\\begin\{document\}|\\end\{document\}/gi, '')
        .replace(/^\s*\\(?:documentclass|usepackage|RequirePackage|title|author|date|maketitle|tableofcontents|pagestyle|thispagestyle|bibliography|bibliographystyle)(?:\[[^\]]*\])?(?:\{[^{}]*\})*\s*$/gmi, '')
        .replace(/\\\(|\\\)|\\\[|\\\]|\$\$/g, '')
        .replace(/(^|[^\\])\$([^$\n]+?)\$/g, '$1$2')
        .trim();
}

function renderLatex(text, display, bold = false) {
    const cleaned = cleanupLatex(text);
    if (!cleaned) return '';
    try {
        if (typeof katex !== 'undefined') {
            const expression = bold ? `\\boldsymbol{${cleaned}}` : cleaned;
            let html = katex.renderToString(expression, { displayMode: display, throwOnError: false, trust: false });
            if (bold) {
                // The weight is Markdown presentation, not a change to the
                // expression copied from the rendered formula's TeX annotation.
                html = html.replace(/(<annotation encoding="application\/x-tex">)[\s\S]*?(<\/annotation>)/,
                    (_, open, close) => open + escapeHtml(cleaned) + close);
            }
            return display
                ? `<span class="math display">${html}</span>`
                : `<span class="math inline">${html}</span>`;
        }
    } catch { }
    return `<code>${escapeHtml(text)}</code>`;
}

function renderLatexLine(line) {
    const text = cleanupLatex(line);
    if (!text) return '';
    try {
        if (typeof katex !== 'undefined') {
            return `<div class="math display">${katex.renderToString(text, { displayMode: true, throwOnError: false, trust: false })}</div>`;
        }
    } catch { }
    return `<code>${escapeHtml(line)}</code>`;
}

function parseOptionalTitle(value) {
    const match = /^\s+(["'])(.*?)\1\s*$/.exec(String(value || ''));
    return match ? match[2] : '';
}

function parseMarkdownImageTarget(value) {
    const target = String(value || '').trim();
    if (!target) return { src: '', title: '' };
    if (target.startsWith('<')) {
        const closeIndex = target.indexOf('>');
        if (closeIndex > 0) {
            return {
                src: target.slice(1, closeIndex).trim(),
                title: parseOptionalTitle(target.slice(closeIndex + 1))
            };
        }
    }
    const titled = /^(\S+)\s+(["'])(.*?)\2\s*$/.exec(target);
    if (titled) return { src: titled[1], title: titled[3] };
    return { src: target, title: '' };
}

function isSafeMediaUrl(value) {
    const trimmed = String(value || '').trim().toLowerCase();
    return !!trimmed &&
        !trimmed.startsWith('javascript:') &&
        !trimmed.startsWith('vbscript:') &&
        !trimmed.startsWith('data:text/html');
}

// Preview links cover page anchors, document paths, and scheme URLs. Only real
// schemes open a separate window; script-capable URLs stay as plain text.
function previewLinkAttributes(target) {
    const href = String(target || '');
    const scheme = /^[A-Za-z][A-Za-z0-9+.-]*:/.exec(href)?.[0].toLowerCase() || '';
    if (scheme === 'javascript:' || scheme === 'vbscript:' || scheme === 'data:') return null;
    // A Windows drive path such as C:\docs\file.md is a document link.
    if (!scheme || /^[A-Za-z]:[\\/]/.test(href)) return '';
    return ' target="_blank" rel="noreferrer"';
}

// Bare URLs in prose become links only where the caller opts in, so editor and
// preview rendering keep treating plain text as plain text.
const bareUrlPattern = /\bhttps?:\/\/[^\s<>"'`\u0001\u0002]+/gi;
const bareUrlCloseOpeners = { ')': '(', ']': '[', '}': '{' };

function trimBareUrlPunctuation(url) {
    let trimmed = String(url || '');
    while (trimmed.length > 0) {
        const last = trimmed[trimmed.length - 1];
        if (/[.,;:!?]/.test(last)) {
            trimmed = trimmed.slice(0, -1);
            continue;
        }
        const opener = bareUrlCloseOpeners[last];
        if (opener && trimmed.split(last).length > trimmed.split(opener).length) {
            trimmed = trimmed.slice(0, -1);
            continue;
        }
        break;
    }
    return trimmed;
}

function linkifyBareUrls(text, stash) {
    // Markdown links are masked first so their targets are never autolinked.
    const markdownLinks = [];
    let out = String(text ?? '').replace(/\[([^\]]+)\]\(((?:[^()\s]|\([^()\s]*\))+)\)/g, (match, label, target) => {
        if (previewLinkAttributes(target) === null) return match;
        markdownLinks.push(match);
        return `\u0002${markdownLinks.length - 1}\u0002`;
    });
    const anchor = value => {
        const attributes = previewLinkAttributes(value);
        if (attributes === null) return null;
        return `<a href="${escapeAttribute(value)}"${attributes}>${escapeHtml(value)}</a>`;
    };
    out = out.replace(/<(https?:\/\/[^\s<>]+)>/gi, (match, url) => {
        const html = anchor(url);
        return html === null ? match : stash(html);
    });
    out = out.replace(bareUrlPattern, match => {
        const url = trimBareUrlPunctuation(match);
        if (!/^https?:\/\/[^\s/?#]+/i.test(url)) return match;
        const html = anchor(url);
        return html === null ? match : `${stash(html)}${match.slice(url.length)}`;
    });
    markdownLinks.forEach((link, index) => {
        out = out.split(`\u0002${index}\u0002`).join(link);
    });
    return out;
}

function resolvePreviewResourceUrl(value, options = {}) {
    const raw = String(value || '').trim();
    const baseHref = options.baseHref || '';
    if (!raw || raw.startsWith('#') || !isSafeMediaUrl(raw)) return raw;
    let resolved = raw;
    if (/^[A-Za-z]:[\\/]/.test(raw)) {
        resolved = `file:///${raw.replace(/\\/g, '/')}`;
    } else if (/^\\\\/.test(raw)) {
        resolved = `file:${raw.replace(/\\/g, '/')}`;
    } else if (!baseHref) {
        resolved = raw.replace(/\\/g, '/');
    } else {
        const normalized = /^[A-Za-z][A-Za-z0-9+.-]*:/.test(raw)
            ? raw
            : raw.replace(/\\/g, '/');
        try {
            resolved = new URL(normalized, baseHref).href;
        } catch {
            resolved = raw;
        }
    }

    return withPreviewResourceVersion(resolved, options);
}

function previewImageKey(value, options = {}) {
    return resolvePreviewResourceUrl(value, { ...options, localResourceVersion: '' });
}

function withPreviewResourceVersion(value, options = {}) {
    const version = String(options.localResourceVersion ?? '').trim();
    if (!version) return value;

    try {
        const url = new URL(value, options.baseHref || document.baseURI);
        if (!isLocalPreviewResourceUrl(url, options)) return value;
        url.searchParams.set('txtaiPreview', version);
        return url.href;
    } catch {
        return value;
    }
}

function isLocalPreviewResourceUrl(url, options = {}) {
    if (url.protocol === 'file:') return true;

    const baseHref = options.baseHref || '';
    if (!baseHref) return false;

    try {
        const baseUrl = new URL(baseHref, document.baseURI);
        return url.origin === baseUrl.origin;
    } catch {
        return false;
    }
}

function resolvePreviewSrcset(value, options = {}) {
    return String(value || '')
        .split(',')
        .map(candidate => {
            const trimmed = candidate.trim();
            if (!trimmed) return '';
            const parts = trimmed.split(/\s+/);
            const url = parts.shift() || '';
            return [resolvePreviewResourceUrl(url, options), ...parts].join(' ');
        })
        .filter(Boolean)
        .join(', ');
}

function renderMarkdownImage(alt, target, options = {}) {
    const parsed = parseMarkdownImageTarget(target);
    if (!isSafeMediaUrl(parsed.src)) return escapeHtml(`![${alt}](${target})`);
    const url = options.resolveImageUrl ? options.resolveImageUrl(parsed.src) : parsed.src;
    return url ? renderPreviewImage(alt, url, options, parsed.title) : escapeHtml(alt);
}

function renderPreviewImage(alt, source, options, imageTitle = '') {
    const title = imageTitle ? ` title="${escapeAttribute(imageTitle)}"` : '';
    if (options.deferLocalImages && !/^data:image\//i.test(source)) {
        return `<img hidden data-preview-image-source="${escapeAttribute(source)}" alt="${escapeAttribute(alt)}"${title} decoding="async">`;
    }
    const imageKey = previewImageKey(source, options);
    if (options.failedImageSources?.has(imageKey)) return escapeHtml(alt);
    const src = resolvePreviewResourceUrl(source, options);
    return `<img src="${escapeAttribute(src)}" alt="${escapeAttribute(alt)}"${title} decoding="async" data-preview-image-key="${escapeAttribute(imageKey)}">`;
}

function renderMarkdownSvgFile(target, options = {}) {
    const source = target.trim();
    const path = source.split(/[?#]/, 1)[0];
    const fileName = path.split(/[\\/]/).at(-1);
    if (!/\.svg$/i.test(fileName) || !isSafeMediaUrl(source)) return null;

    const url = options.resolveImageUrl ? options.resolveImageUrl(source) : source;
    return url ? renderPreviewImage(fileName, url, options) : null;
}

function renderSvgFence(source) {
    const svgNamespace = 'http://www.w3.org/2000/svg';
    const svg = new DOMParser().parseFromString(normalizeSvgEntities(source).trim(), 'image/svg+xml').documentElement;
    if (svg?.localName !== 'svg' || (svg.namespaceURI && svg.namespaceURI !== svgNamespace)) return null;

    if (!svg.namespaceURI) svg.removeAttribute('xmlns');
    const markup = svg.namespaceURI ? svg.outerHTML : svg.outerHTML.replace(/^<svg\b/, `<svg xmlns="${svgNamespace}"`);
    // The SVG image context keeps scripts and external resources isolated from the preview.
    const src = `data:image/svg+xml,${encodeURIComponent(markup)}`;
    const title = [...svg.children].find(child => child.localName === 'title')?.textContent || '';
    return `<div><img src="${src}" alt="${escapeAttribute(title)}" decoding="async"></div>`;
}

// Generated SVG can contain bare ampersands (e.g. S&P) in labels and attributes.
// Leave XML references and literal sections intact while escaping text for XML.
function normalizeSvgEntities(source) {
    return (source || '').replace(
        /<!\[CDATA\[[\s\S]*?\]\]>|<!--[\s\S]*?-->|<\?[\s\S]*?\?>|&(?:#\d+|#x[\da-fA-F]+|[a-zA-Z_:][\w.:-]*);|&/g,
        token => {
            if (token === '&') return '&amp;';
            if (/^&nbsp;$/i.test(token)) return '&#160;';
            return token;
        });
}

function sanitizeHtml(html, options = {}) {
    const template = document.createElement('template');
    template.innerHTML = html || '';
    template.content.querySelectorAll('script, iframe, object, embed, base, link, meta').forEach(node => {
        node.replaceWith(document.createComment('blocked by TxtAIEditor preview'));
    });
    template.content.querySelectorAll('*').forEach(node => {
        [...node.attributes].forEach(attr => {
            const name = attr.name.toLowerCase();
            const value = attr.value.trim().toLowerCase();
            if (name === 'data-markdown-task-line' || name.startsWith('on') || value.startsWith('javascript:') || value.startsWith('data:text/html')) {
                node.removeAttribute(attr.name);
            }
        });
    });
    template.content.querySelectorAll('img[src]').forEach(node => {
        const rawSrc = node.getAttribute('src');
        const imageKey = previewImageKey(rawSrc, options);
        if (options.failedImageSources?.has(imageKey)) {
            node.replaceWith(document.createTextNode(node.getAttribute('alt') || ''));
            return;
        }
        node.setAttribute('src', resolvePreviewResourceUrl(rawSrc, options));
        node.dataset.previewImageKey = imageKey;
    });
    template.content.querySelectorAll('video[src], audio[src], source[src], track[src]').forEach(node => {
        node.setAttribute('src', resolvePreviewResourceUrl(node.getAttribute('src'), options));
    });
    template.content.querySelectorAll('img[srcset], source[srcset]').forEach(node => {
        node.setAttribute('srcset', resolvePreviewSrcset(node.getAttribute('srcset'), options));
    });
    template.content.querySelectorAll('video[poster]').forEach(node => {
        node.setAttribute('poster', resolvePreviewResourceUrl(node.getAttribute('poster'), options));
    });
    return template.innerHTML;
}

function normalizeCodeSpanText(value) {
    const normalized = String(value ?? '').replace(/\s*\n\s*/g, ' ');
    if (normalized.length >= 2 &&
        normalized.startsWith(' ') &&
        normalized.endsWith(' ') &&
        /[^ ]/.test(normalized.slice(1, -1))) {
        return normalized.slice(1, -1);
    }
    return normalized;
}

function stashCodeSpans(value, stash) {
    const source = String(value ?? '');
    let result = '';
    let index = 0;
    while (index < source.length) {
        if (source[index] !== '`') {
            result += source[index++];
            continue;
        }
        const openerStart = index;
        while (index < source.length && source[index] === '`') index++;
        const delimiter = source.slice(openerStart, index);
        const closeIndex = source.indexOf(delimiter, index);
        if (closeIndex < 0) {
            result += delimiter;
            continue;
        }
        result += stash(`<code>${escapeHtml(normalizeCodeSpanText(source.slice(index, closeIndex)))}</code>`);
        index = closeIndex + delimiter.length;
    }
    return result;
}

function replaceInlineMath(value, render) {
    return value
        .replace(/\\\[([\s\S]+?)\\\]/g, (_, expr) => render(expr, true))
        .replace(/\\\(([\s\S]+?)\\\)/g, (_, expr) => render(expr, false))
        .replace(/\$\$([\s\S]+?)\$\$/g, (_, expr) => render(expr, true))
        // Single-dollar delimiters touch the expression. A dollar followed by
        // a digit can open math but cannot close it, as in "$83, $1.5T".
        .replace(/(^|[^\w\\$])\$(?![\s$])((?:\\[^\r\n]|[^\\$\r\n])+?)(?<!\s)\$(?![\d$])/g,
            (_, prefix, expr) => `${prefix}${render(expr, false)}`);
}

function stashInlineMath(value, stash, mathFragments, normalizeExpression) {
    return replaceInlineMath(value, (expr, display) => {
        if (normalizeExpression) expr = normalizeExpression(expr);
        const index = mathFragments.push({ expr, display }) - 1;
        return stash(`<span data-txtai-math-index="${index}"></span>`);
    });
}

function renderInlineMathFragments(html, mathFragments) {
    if (!mathFragments.length) return html;
    const template = document.createElement('template');
    template.innerHTML = html;
    for (const placeholder of template.content.querySelectorAll('span[data-txtai-math-index]')) {
        const fragment = mathFragments[Number(placeholder.dataset.txtaiMathIndex)];
        if (!fragment) continue;
        // Markdown and inline HTML emphasis must be known before KaTeX picks
        // its glyph fonts. Inheriting CSS font-weight does not select bold math.
        placeholder.outerHTML = renderLatex(fragment.expr, fragment.display, !!placeholder.closest('strong,b'));
    }
    return template.innerHTML;
}

function containsInlineMath(text) {
    let found = false;
    // Use the same delimiter rules as rendering, with literal code spans masked.
    const source = stashCodeSpans(String(text ?? ''), () => '\u0001');
    replaceInlineMath(source, () => { found = true; return '\u0001'; });
    return found;
}

function sanitizeInlineHtmlTag(tag) {
    const raw = String(tag || '');
    const match = /^<\/?\s*([A-Za-z][A-Za-z0-9:-]*)([^<>]*?)\s*\/?>$/.exec(raw);
    if (!match) return escapeHtml(raw);
    const isClosing = /^<\s*\//.test(raw);
    const tagName = match[1].toLowerCase();
    const allowedInlineTags = new Set([
        'span', 'strong', 'em', 'b', 'i', 'u', 'big', 'small', 'mark', 's', 'code', 'sub', 'sup', 'kbd',
        'a', 'img', 'table', 'thead', 'tbody', 'tr', 'th', 'td', 'div', 'p', 'br', 'font', 'center', 'hr',
        'h1', 'h2', 'h3', 'h4', 'h5', 'h6',
        'ruby', 'rb', 'rt', 'rp', 'rtc'
    ]);
    if (!allowedInlineTags.has(tagName)) return escapeHtml(raw);
    if (isClosing) return `</${tagName}>`;

    const rawAttrs = match[2] || '';
    const cleanAttrs = rawAttrs
        .replace(/\bon[a-z]+\s*=\s*(?:"[^"]*"|'[^']*'|[^\s>]+)/gi, '')
        .replace(/(?:href|src)\s*=\s*(?:"\s*javascript:[^"]*"|'\s*javascript:[^']*')/gi, '');

    const isSelfClosing = /\/>\s*$/.test(raw) || tagName === 'img' || tagName === 'br' || tagName === 'hr';
    return `<${tagName}${cleanAttrs}${isSelfClosing ? ' /' : ''}>`;
}

function stashHtmlTags(value, stash) {
    return value.replace(/<\/?[A-Za-z][A-Za-z0-9:-]*(?:\s+[^<>]*?)?\s*\/?>/g, tag => {
        return stash(sanitizeInlineHtmlTag(tag));
    });
}

function inlineMarkdown(text, options = {}) {
    const fragments = [];
    const mathFragments = [];
    const stash = html => {
        const token = `\u0001${fragments.length}\u0001`;
        fragments.push(html);
        return token;
    };
    let out = String(text ?? '');
    out = stashCodeSpans(out, stash);
    out = out.replace(/(?<!\\)!\[\[([^\]\n]+)\]\]/g, (match, target) => {
        const image = renderMarkdownSvgFile(target, options);
        return image === null ? match : stash(image);
    });
    out = out.replace(/!\[([^\]]*)\]\(([^)]*)\)/g, (_, alt, target) => stash(renderMarkdownImage(alt, target, options)));
    out = stashInlineMath(out, stash, mathFragments, options.normalizeInlineMath);
    if (options.allowHtml !== false) {
        out = stashHtmlTags(out, stash);
    } else if (options.allowUnderline) {
        out = out.replace(/(?<!\\)<\/?u>/gi, tag => stash(tag.toLowerCase()));
    }
    // Block parsing has already treated an escaped list marker as plain text.
    out = out.replace(/^([ \t]*\d+)\\([.)])(?=[ \t])/, '$1$2');
    if (options.autolinkBareUrls) out = linkifyBareUrls(out, stash);
    out = escapeHtml(out);
    // Preserve Markdown-escaped angle brackets as visible text, while keeping
    // them HTML-escaped so tags and autolinks cannot be created.
    out = out.replace(/\\(&lt;|&gt;)/g, '$1');
    // The source is escaped already, so the captured target is attribute-safe
    // as-is; re-escaping would double-encode query separators in href values.
    out = out.replace(/\[([^\]]+)\]\(((?:[^()\s]|\([^()\s]*\))+)\)/g, (match, label, target) => {
        const attributes = previewLinkAttributes(target);
        return attributes === null ? match : `<a href="${target}"${attributes}>${label}</a>`;
    });
    out = out.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
    out = out.replace(/\*([^*]+)\*/g, '<em>$1</em>');
    out = out.replace(underscoreEmphasis, (_, marker, body) => {
        if (marker.length === 1) return `<em>${body}</em>`;
        if (marker.length === 2) return `<strong>${body}</strong>`;
        return `<strong><em>${body}</em></strong>`;
    });
    out = out.replace(/==([^=]+)==/g, '<mark>$1</mark>');
    out = out.replace(/~~([^~]+)~~/g, '<s>$1</s>');
    fragments.forEach((fragment, index) => {
        out = out.split(`\u0001${index}\u0001`).join(fragment);
    });
    return sanitizeHtml(renderInlineMathFragments(out, mathFragments), options);
}

function renderAozoraLine(line) {
    let html = escapeHtml(line);
    html = html.replace(/《《([\s\S]+?)》》/g, '<span style="text-emphasis: sesame; -webkit-text-emphasis: sesame;">$1</span>');
    html = html.replace(/[|｜]([^《\n\r]+?)《([^》\n\r]+?)》/g, '<ruby>$1<rt>$2</rt></ruby>');
    html = html.replace(/([\u4e00-\u9faf\u3400-\u4dbf\uF900-\uFAFF]+?)《([^》\n\r]+?)》/g, '<ruby>$1<rt>$2</rt></ruby>');
    html = html.replace(/［＃太字］([\s\S]*?)［＃太字終わり］/g, '<strong>$1</strong>');
    html = html.replace(/［＃斜体］([\s\S]*?)［＃斜体終わり］/g, '<em>$1</em>');
    html = html.replace(/［＃[\s\S]*?］/g, '');
    return `<p class="aozora">${html}</p>`;
}

function fencedCodeInfo(line) {
    const match = /^( {0,3})(`{3,}|~{3,})(.*)$/.exec(line || '');
    if (!match) return null;
    const info = (match[3] || '').trim();
    if (match[2].startsWith('`') && info.includes('`')) return null;
    return {
        marker: match[2][0],
        length: match[2].length,
        language: String(info.split(/\s+/)[0] || '').replace(/[^A-Za-z0-9_+-]/g, '')
    };
}

function isFencedCodeClose(line, fence) {
    const trimmed = (line || '').trim();
    if (!trimmed || !trimmed.startsWith(fence.marker.repeat(fence.length))) return false;
    for (const ch of trimmed) {
        if (ch !== fence.marker) return false;
    }
    return trimmed.length >= fence.length;
}

function collectFencedCodeBlock(startLine, maxLine, getLine, options = {}) {
    const fence = fencedCodeInfo(getLine(startLine));
    if (!fence) return null;
    const parts = [];
    for (let line = startLine + 1; line <= maxLine; line++) {
        const text = getLine(line);
        if (text === undefined) {
            return { pending: true, endLine: line, extendRangeEnd: line };
        }
        if (isFencedCodeClose(text, fence)) {
            return { code: parts.join('\n'), language: fence.language, endLine: line, closed: true };
        }
        parts.push(text);
    }
    if (options.requireClosedFence) return null;
    return { code: parts.join('\n'), language: fence.language, endLine: maxLine };
}

function renderFencedCodeBlock(block, options = {}) {
    const lang = (block.language || '').toLowerCase();
    if (lang === 'svg' && block.closed) {
        const image = renderSvgFence(block.code);
        if (image) return image;
    }
    if (options.renderCharts && block.closed && isChartFence(lang)) {
        return `<div class="chart-block" data-chart-language="${lang}" data-chart-source="${escapeAttribute(block.code)}"></div>`;
    }
    if (lang === 'mermaid' && (block.closed || !options.deferOpenDiagrams)) {
        const cachedSvg = diagramRenderer === 'mermaid' ? mermaidCache.get(block.code) : null;
        const attributes = `data-diagram-version="${diagramRevision}" data-code="${escapeAttribute(block.code)}"`;
        if (cachedSvg) {
            return `<div class="mermaid-block rendered" ${attributes}>${cachedSvg}</div>`;
        }
        return `<div class="mermaid-block" ${attributes}>${escapeHtml(options.diagramLoadingText ?? 'Rendering...')}</div>`;
    }
    if (lang === 'latex' || lang === 'math') {
        return renderLatexLine(block.code);
    }
    const langClass = block.language ? ` class="language-${escapeAttribute(block.language)}"` : '';
    const pre = `<pre><code${langClass}>${escapeHtml(block.code)}</code></pre>`;
    if (!options.codeCopyLabel) return pre;
    // The live preview wraps fenced code so a copy button can sit in the
    // top-right corner; the button copies only the code body.
    const label = escapeAttribute(options.codeCopyLabel);
    return `<div class="code-block-copy"><button type="button" class="code-copy" data-code-copy aria-live="polite" aria-label="${label}">${escapeHtml(options.codeCopyLabel)}</button>${pre}</div>`;
}

function isDisplayMathFence(line) {
    const trimmed = (line || '').trim();
    return trimmed === '$$' || trimmed === '\\[';
}

function isDisplayMathClose(line, opener) {
    const trimmed = (line || '').trim();
    return opener === '$$' ? trimmed === '$$' : trimmed === '\\]';
}

function collectDisplayMathBlock(startLine, maxLine, getLine) {
    const opener = (getLine(startLine) || '').trim();
    const parts = [];
    for (let line = startLine + 1; line <= maxLine; line++) {
        const text = getLine(line);
        if (text === undefined) {
            return { pending: true, endLine: line, extendRangeEnd: line };
        }
        if (isDisplayMathClose(text, opener)) {
            return { text: parts.join('\n'), endLine: line, closed: true };
        }
        parts.push(text);
    }
    return { text: parts.join('\n'), endLine: maxLine, closed: false };
}

function regexEscape(value) {
    return String(value ?? '').replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

function countRegexMatches(value, regex) {
    let count = 0;
    regex.lastIndex = 0;
    while (regex.exec(value) !== null) {
        count++;
    }
    return count;
}

function isLatexDocumentControlLine(line) {
    const trimmed = stripLatexCommentLine(line).trim();
    if (!trimmed) return true;
    if (/^\\(?:begin|end)\{document\}\s*$/i.test(trimmed)) return true;
    return /^\\(?:documentclass|usepackage|RequirePackage|title|author|date|maketitle|tableofcontents|pagestyle|thispagestyle|bibliography|bibliographystyle)(?:\s|\[|\{|$)/i.test(trimmed);
}

function isLatexStandaloneClosingLine(line) {
    return /^\\end\{[^}]+\}\s*$/.test(stripLatexCommentLine(line).trim());
}

function latexDelimiterInfo(line) {
    const trimmed = stripLatexCommentLine(line).trim();
    const opener = trimmed.startsWith('$$')
        ? '$$'
        : trimmed.startsWith('\\[')
            ? '\\['
            : trimmed.startsWith('\\(')
                ? '\\('
                : '';
    if (!opener) return null;

    const closer = opener === '$$' ? '$$' : opener === '\\[' ? '\\]' : '\\)';
    if (trimmed.slice(opener.length).includes(closer)) return null;
    return { opener, closer };
}

function collectLatexDelimitedBlock(startLine, maxLine, getLine, delimiter) {
    const parts = [];
    for (let line = startLine; line <= maxLine; line++) {
        const text = getLine(line);
        if (text === undefined) {
            return { pending: true, endLine: line, extendRangeEnd: line };
        }
        parts.push(text);
        if (line > startLine && stripLatexCommentLine(text).includes(delimiter.closer)) {
            return { text: parts.join('\n'), endLine: line };
        }
    }
    return { text: parts.join('\n'), endLine: maxLine };
}

function latexEnvironmentStart(line) {
    const match = /\\begin\{([^}]+)\}/.exec(stripLatexCommentLine(line));
    if (!match) return null;
    const name = match[1].trim();
    return name && name.toLowerCase() !== 'document' ? name : null;
}

function collectLatexEnvironmentBlock(startLine, maxLine, getLine, environmentName) {
    const escapedName = regexEscape(environmentName);
    const beginPattern = new RegExp(`\\\\begin\\{${escapedName}\\}`, 'g');
    const endPattern = new RegExp(`\\\\end\\{${escapedName}\\}`, 'g');
    const parts = [];
    let depth = 0;

    for (let line = startLine; line <= maxLine; line++) {
        const text = getLine(line);
        if (text === undefined) {
            return { pending: true, endLine: line, extendRangeEnd: line };
        }

        parts.push(text);
        const uncommented = stripLatexCommentLine(text);
        depth += countRegexMatches(uncommented, beginPattern);
        depth -= countRegexMatches(uncommented, endPattern);
        if (depth <= 0) {
            return { text: parts.join('\n'), endLine: line };
        }
    }

    return { text: parts.join('\n'), endLine: maxLine };
}

function renderLatexBlockAt(lineNumber, maxLine, getLine) {
    const line = getLine(lineNumber);
    if (line === undefined) return null;
    const trimmed = stripLatexCommentLine(line).trim();
    if (!trimmed || isLatexDocumentControlLine(line) || isLatexStandaloneClosingLine(line)) {
        return { html: '', endLine: lineNumber };
    }

    const delimiter = latexDelimiterInfo(line);
    if (delimiter) {
        const block = collectLatexDelimitedBlock(lineNumber, maxLine, getLine, delimiter);
        if (block?.pending) return block;
        return { html: renderLatexLine(block.text), endLine: block.endLine };
    }

    const environmentName = latexEnvironmentStart(line);
    if (environmentName) {
        const block = collectLatexEnvironmentBlock(lineNumber, maxLine, getLine, environmentName);
        if (block?.pending) return block;
        return { html: renderLatexLine(block.text), endLine: block.endLine };
    }

    return { html: renderLatexLine(line), endLine: lineNumber };
}

function htmlBlockTagName(line) {
    const trimmed = (line || '').trim();
    const match = /^<([A-Za-z][A-Za-z0-9:-]*)(?:\s[^>]*)?>/.exec(trimmed);
    if (!match) return '';
    const tag = match[1].toLowerCase();
    return [
        'h1', 'h2', 'h3', 'h4', 'h5', 'h6',
        'p', 'div', 'center', 'figure', 'figcaption',
        'ol', 'ul', 'li', 'table', 'thead', 'tbody', 'tr', 'th', 'td', 'pre', 'code'
    ].includes(tag) ? tag : '';
}

function createHtmlTableEndDetector() {
    // Skip comments and quoted attributes when looking for nested table tags.
    // The last alternative carries a partial comment or tag to the next line.
    const markupPattern = /<!--[\s\S]*?-->|<(\/?)([a-z][\w:-]*)(?=[\s/>])(?:[^<>"']|"[^"]*"|'[^']*')*>|(<!--[\s\S]*|<\/?[a-z][\s\S]*)/gi;
    let depth = 0;
    let partialMarkup = '';

    return text => {
        const markup = partialMarkup + text;
        partialMarkup = '';
        for (const [, closing, tag, partial] of markup.matchAll(markupPattern)) {
            if (partial) {
                partialMarkup = `${partial}\n`;
                break;
            }
            if (tag?.toLowerCase() !== 'table') continue;
            depth += closing ? -1 : 1;
            if (depth === 0) return true;
        }
        return false;
    };
}

function collectHtmlBlock(startLine, maxLine, getLine) {
    const tag = htmlBlockTagName(getLine(startLine));
    if (!tag) return null;
    const closePattern = new RegExp(`</${tag}\\s*>`, 'i');
    const isBlockEnd = tag === 'table' ? createHtmlTableEndDetector() : text => closePattern.test(text);
    const parts = [];
    for (let line = startLine; line <= maxLine; line++) {
        const text = getLine(line);
        if (text === undefined) {
            return { pending: true, endLine: line, extendRangeEnd: line };
        }
        parts.push(text);
        if (isBlockEnd(text)) return { html: parts.join('\n'), endLine: line };
    }
    return { html: parts.join('\n'), endLine: maxLine };
}

function splitTableRow(line) {
    return parseMarkdownTableRow(line)?.cells.map(cell => cell.text.replace(/\\\|/g, '|').trim()) || null;
}

function tableRowContainsInlineMath(line) {
    return splitTableRow(line)?.some(containsInlineMath) ?? false;
}

function isTableSeparator(line) {
    const cells = splitTableRow(line);
    return !!cells?.length && cells.every(cell => /^:?-{3,}:?$/.test(cell.replace(/\s+/g, '')));
}

function isMarkdownTableStart(lineNumber, getLine) {
    const current = getLine(lineNumber);
    const next = getLine(lineNumber + 1);
    return current !== undefined && next !== undefined && !!splitTableRow(current) && isTableSeparator(next);
}

function collectMarkdownTableBlock(startLine, maxLine, getLine) {
    if (!isMarkdownTableStart(startLine, getLine)) return null;
    const header = splitTableRow(getLine(startLine));
    const separator = splitTableRow(getLine(startLine + 1));
    const rows = [];
    let endLine = startLine + 1;
    for (let line = startLine + 2; line <= maxLine; line++) {
        const text = getLine(line);
        if (text === undefined) {
            return { pending: true, endLine: line, extendRangeEnd: line };
        }
        const row = splitTableRow(text);
        if (!row || isTableSeparator(text)) break;
        rows.push(row);
        endLine = line;
    }
    return { header, separator, rows, startLine, sourceLines: Array.from({ length: endLine - startLine + 1 }, (_, index) => getLine(startLine + index)), endLine };
}

function findFencedCodeBlockContaining(lineNumber, maxLine, getLine, scanCache) {
    const targetLine = Math.min(Math.max(1, Number(lineNumber || 1)), maxLine);
    let firstKnownLine = targetLine;
    while (firstKnownLine > 1 && !scanCache?.has(firstKnownLine - 1) && getLine(firstKnownLine - 1) !== undefined) {
        firstKnownLine--;
    }

    let { openFence = null, startLine = 0 } = scanCache?.get(firstKnownLine - 1) || {};

    for (let line = firstKnownLine; line <= targetLine; line++) {
        const text = getLine(line);
        if (text === undefined) return null;

        if (openFence) {
            if (isFencedCodeClose(text, openFence)) {
                scanCache?.set(line, { openFence: null, startLine: 0 });
                if (targetLine <= line) {
                    return {
                        kind: 'code',
                        startLine,
                        endLine: line,
                        bodyStartLine: startLine + 1,
                        bodyEndLine: line - 1,
                        language: openFence.language
                    };
                }
                openFence = null;
                startLine = 0;
            } else {
                scanCache?.set(line, { openFence, startLine });
            }
            continue;
        }

        const fence = fencedCodeInfo(text);
        if (fence) {
            openFence = fence;
            startLine = line;
        }
        scanCache?.set(line, { openFence, startLine });
    }

    if (openFence && startLine > 0) {
        const block = collectFencedCodeBlock(startLine, maxLine, getLine);
        if (block && !block.pending && targetLine <= block.endLine) {
            return {
                kind: 'code',
                startLine,
                endLine: block.endLine,
                bodyStartLine: startLine + 1,
                bodyEndLine: block.endLine - 1,
                language: openFence.language
            };
        }
    }

    return null;
}

function findMarkdownTableBlockContaining(lineNumber, maxLine, getLine) {
    const targetLine = Math.min(Math.max(1, Number(lineNumber || 1)), maxLine);
    for (let startLine = targetLine; startLine >= 1; startLine--) {
        const text = getLine(startLine);
        if (text === undefined) return null;
        if (!splitTableRow(text) && startLine < targetLine) break;
        if (!isMarkdownTableStart(startLine, getLine)) continue;

        const block = collectMarkdownTableBlock(startLine, maxLine, getLine);
        if (block && !block.pending && targetLine >= startLine && targetLine <= block.endLine) {
            return {
                kind: 'table',
                startLine,
                endLine: block.endLine,
                separatorLine: startLine + 1
            };
        }
    }

    return null;
}

function findDisplayMathBlockContaining(lineNumber, maxLine, getLine, scanCache) {
    const targetLine = Math.min(Math.max(1, Number(lineNumber || 1)), maxLine);
    let firstKnownLine = targetLine;
    while (firstKnownLine > 1 && !scanCache?.has(firstKnownLine - 1) && getLine(firstKnownLine - 1) !== undefined) {
        firstKnownLine--;
    }

    let { opener = '', startLine = 0 } = scanCache?.get(firstKnownLine - 1) || {};
    for (let line = firstKnownLine; line <= maxLine; line++) {
        const text = getLine(line);
        if (text === undefined) return null;

        if (opener) {
            if (isDisplayMathClose(text, opener)) {
                scanCache?.set(line, { opener: '', startLine: 0 });
                if (targetLine >= startLine && targetLine <= line) {
                    return {
                        kind: 'math',
                        startLine,
                        endLine: line,
                        bodyStartLine: startLine + 1,
                        bodyEndLine: line - 1,
                        opener
                    };
                }

                opener = '';
                startLine = 0;
                if (line >= targetLine) return null;
            } else {
                scanCache?.set(line, { opener, startLine });
            }
            continue;
        }

        if (line > targetLine) return null;
        if (isDisplayMathFence(text)) {
            opener = (text || '').trim();
            startLine = line;
        }
        scanCache?.set(line, { opener, startLine });
    }

    return null;
}

function isEditableParagraphLine(line, options = {}) {
    if (!isParagraphLine(String(line ?? ''), options)) return false;
    if (fencedCodeInfo(line)) return false;
    if (htmlBlockTagName(line)) return false;
    if (isDisplayMathFence(line)) return false;
    return true;
}

function paragraphRunExceedsMergeLimit(lineNumber, maxLine, getLine, options = {}) {
    const targetLine = Math.min(Math.max(1, Number(lineNumber || 1)), maxLine);
    const limit = maxMergedParagraphLines(options);
    let count = 1;

    for (let line = targetLine - 1; line >= 1 && count <= limit; line--) {
        const text = getLine(line);
        if (text === undefined || !isEditableParagraphLine(text, options) || isMarkdownTableStart(line, getLine)) break;
        count++;
    }

    for (let line = targetLine + 1; line <= maxLine && count <= limit; line++) {
        const text = getLine(line);
        if (text === undefined || !isEditableParagraphLine(text, options) || isMarkdownTableStart(line, getLine)) break;
        count++;
    }

    return count > limit;
}

function paragraphBlockBoundsAt(lineNumber, maxLine, getLine, options = {}) {
    const targetLine = Math.min(Math.max(1, Number(lineNumber || 1)), maxLine);
    const targetText = getLine(targetLine);
    if (targetText === undefined || !isEditableParagraphLine(targetText, options)) {
        return null;
    }

    let startLine = targetLine;
    for (let line = targetLine - 1; line >= 1; line--) {
        const text = getLine(line);
        if (text === undefined || !isEditableParagraphLine(text, options) || isMarkdownTableStart(line, getLine)) break;
        startLine = line;
    }

    let endLine = targetLine;
    for (let line = targetLine + 1; line <= maxLine; line++) {
        const text = getLine(line);
        if (text === undefined || !isEditableParagraphLine(text, options) || isMarkdownTableStart(line, getLine)) break;
        endLine = line;
    }

    if (endLine - startLine + 1 > maxMergedParagraphLines(options)) {
        return null;
    }

    return endLine > startLine ? { kind: 'paragraph', startLine, endLine } : null;
}

function findEditablePreviewBlockContaining(lineNumber, maxLine, getLine, options = {}) {
    if (!lineNumber || lineNumber < 1) return null;
    // Fence boundaries own their contents, even when a source line starts with
    // a Markdown list marker such as the + operator in a LaTeX expression.
    // These checkpoints are owned by a single render pass. Reuse the scanned
    // prefix across rows without carrying stale fence state through an edit.
    return findFencedCodeBlockContaining(lineNumber, maxLine, getLine, options.blockContextCache?.code) ||
        findDisplayMathBlockContaining(lineNumber, maxLine, getLine, options.blockContextCache?.math) ||
        (options.renderListsAsBlocks !== false
        ? findMarkdownListBlockContaining(lineNumber, maxLine, getLine, options)
        : null) ||
        findMarkdownTableBlockContaining(lineNumber, maxLine, getLine) ||
        paragraphBlockBoundsAt(lineNumber, maxLine, getLine, options);
}

function renderMarkdownTableBlock(block, options = {}) {
    const aligns = block.separator.map(tableAlignment);
    const cellStyle = (content, i) => {
        const hasBr = /<br\s*\/?>/i.test(content);
        const align = aligns[i] || '';
        if (align) return ` style="text-align:${align}${hasBr ? ';white-space:pre-line' : ''}"`;
        return hasBr ? ' style="white-space:pre-line"' : '';
    };
    if (options.editableTableRow) {
        const row = (line, header) => options.editableTableRow(
            block.sourceLines[line - block.startLine], line, header, aligns, block.header.length);
        let html = `<table><thead>${row(block.startLine, true)}</thead><tbody>`;
        for (let line = block.startLine + 2; line <= block.endLine; line++) html += row(line, false);
        return `${html}</tbody></table>`;
    }
    const renderRow = (cells, tag, source) => {
        const escapedRow = /^\s*\\\||\|\s*\\\s*$/.test(source);
        const cellOptions = {
            ...options,
            normalizeInlineMath(expression) {
                const normalized = expression.replace(/(?<!\\)\\</g, '<');
                // Escaped table rows can contain a doubled thin-space command.
                // Keep TeX row breaks inside environments such as aligned.
                return escapedRow && !normalized.includes('\\begin{')
                    ? normalized.replace(/(?<!\\)\\\\,/g, '\\,')
                    : normalized;
            }
        };
        const count = Math.max(block.header.length, cells.length);
        const renderedCells = Array.from({ length: count }, (_, i) => {
            const cell = cells[i] || '';
            const processed = cell.replace(/<br\s*\/?>/gi, '\u0003');
            const rendered = inlineMarkdown(processed, cellOptions).replace(/\u0003/g, '<br>');
            return `<${tag}${cellStyle(cell, i)}>${rendered || '&nbsp;'}</${tag}>`;
        });
        return `<tr>${renderedCells.join('')}</tr>`;
    };
    const header = renderRow(block.header, 'th', block.sourceLines[0]);
    const rows = block.rows.map((cells, index) => renderRow(cells, 'td', block.sourceLines[index + 2]));
    return `<table><thead>${header}</thead><tbody>${rows.join('')}</tbody></table>`;
}

function indentColumnLength(value, tabSize = 4) {
    let column = 0;
    for (const ch of String(value || '')) {
        if (ch === '\t') {
            column += Math.max(1, tabSize) - (column % Math.max(1, tabSize));
        } else {
            column++;
        }
    }
    return column;
}

function stripIndentColumns(line, columns, tabSize = 4) {
    const text = String(line || '');
    const target = Math.max(0, Number(columns || 0));
    let column = 0;
    let index = 0;
    while (index < text.length && column < target) {
        const ch = text[index];
        if (ch !== ' ' && ch !== '\t') break;
        column += ch === '\t'
            ? Math.max(1, tabSize) - (column % Math.max(1, tabSize))
            : 1;
        index++;
    }
    return text.slice(index);
}

function leadingWhitespaceLength(line, tabSize = 4) {
    const match = /^(\s*)/.exec(line || '');
    return match ? indentColumnLength(match[1], tabSize) : 0;
}

function listItemInfo(text, options = {}) {
    const tabSize = Number(options.tabSize || 4);
    const match = /^([ \t]*)([-*+]|\d+[.)])([ \t]+)(?:\[([ xX])\](?:[ \t]+|$))?(.*)$/.exec(text || '');
    if (!match) return null;
    const ordered = /^\d/.test(match[2]);
    const taskMarkerColumn = match[4] === undefined ? null : match[1].length + match[2].length + match[3].length + 1;
    return {
        type: ordered ? 'ol' : 'ul',
        indent: indentColumnLength(match[1], tabSize),
        marker: match[2],
        content: match[5],
        startNum: ordered ? Number.parseInt(match[2], 10) : 1,
        taskChecked: taskMarkerColumn === null ? null : match[4].toLowerCase() === 'x',
        taskMarkerColumn
    };
}

function renderMarkdownTaskCheckbox(info, lineNumber, interactive) {
    const control = interactive && lineNumber > 0 ? ` data-markdown-task-line="${lineNumber}"` : ' disabled';
    return `<input type="checkbox" contenteditable="false"${control}${info.taskChecked ? ' checked' : ''}>`;
}

function isMarkdownListStart(lineNumber, getLine, options = {}) {
    const current = listItemInfo(getLine(lineNumber), options);
    if (!current) return false;
    const previous = getLine(lineNumber - 1);
    const previousItem = listItemInfo(previous, options);
    if (previousItem) return previousItem.indent > current.indent;
    return true;
}

function collectMarkdownListBlock(startLine, maxLine, getLine, options = {}) {
    const first = listItemInfo(getLine(startLine), options);
    if (!first) return null;

    const lines = [];
    let endLine = startLine;
    for (let lineNumber = startLine; lineNumber <= maxLine; lineNumber++) {
        const line = getLine(lineNumber);
        if (line === undefined) {
            return { pending: true, endLine: lineNumber, extendRangeEnd: lineNumber };
        }

        const item = listItemInfo(line, options);
        if (item) {
            if (item.indent < first.indent) break;
            lines.push(line);
            endLine = lineNumber;
            continue;
        }

        if (!String(line || '').trim()) {
            const tabSize = Number(options.tabSize || 4);
            let hasContinuation = false;
            for (let peek = lineNumber + 1; peek <= maxLine; peek++) {
                const peekLine = getLine(peek);
                if (peekLine === undefined) {
                    return { pending: true, endLine: peek, extendRangeEnd: peek };
                }
                const peekTrimmed = String(peekLine || '').trim();
                if (!peekTrimmed) continue;
                const peekItem = listItemInfo(peekLine, options);
                if (peekItem && peekItem.indent >= first.indent) {
                    hasContinuation = true;
                } else if (leadingWhitespaceLength(peekLine, tabSize) > first.indent) {
                    hasContinuation = true;
                }
                break;
            }
            if (hasContinuation) {
                lines.push(line);
                endLine = lineNumber;
                continue;
            }
            break;
        }
        if (leadingWhitespaceLength(line, Number(options.tabSize || 4)) > first.indent) {
            lines.push(line);
            endLine = lineNumber;
            continue;
        }

        break;
    }

    return lines.length ? { lines, startLine, endLine, baseIndent: first.indent } : null;
}

function findMarkdownListBlockContaining(lineNumber, maxLine, getLine, options = {}) {
    const targetLine = Math.min(Math.max(1, Number(lineNumber || 1)), maxLine);
    let containingBlock = null;
    for (let startLine = targetLine; startLine >= 1; startLine--) {
        const text = getLine(startLine);
        if (text === undefined) return containingBlock;
        // collectMarkdownListBlock cannot cross unindented non-list text.
        // Stop at that boundary instead of searching the entire cached prefix.
        if (String(text).trim() && !listItemInfo(text, options) &&
            leadingWhitespaceLength(text, Number(options.tabSize || 4)) === 0) return containingBlock;
        if (!isMarkdownListStart(startLine, getLine, options)) continue;

        const block = collectMarkdownListBlock(startLine, maxLine, getLine, options);
        if (block && !block.pending && targetLine >= block.startLine && targetLine <= block.endLine) {
            containingBlock = {
                kind: 'list',
                startLine: block.startLine,
                endLine: block.endLine
            };
            if (!options.outermostList) return containingBlock;
        }
    }

    return containingBlock;
}

function renderListContinuationParagraph(lines, startIndex, parentIndent, options = {}) {
    const tabSize = Number(options.tabSize || 4);
    const paragraphs = [];
    const paragraphIndexes = [];
    let index = startIndex;
    while (index < lines.length) {
        const text = lines[index];
        if (listItemInfo(text, options)) break;
        if (!String(text || '').trim()) {
            // Preview editing needs a physical line host between list items.
            // Keep ordinary preview whitespace handling and fenced code intact.
            if (options.editableListContinuation && !fencedCodeInfo(paragraphs[0] || '')) {
                if (paragraphs.length) break;
                const sourceLine = Number(options.sourceStartLine || 1) + index;
                return {
                    html: `<p data-markdown-list-line="${sourceLine}">${options.editableListContinuation(text, sourceLine, 0)}</p>`,
                    nextIndex: index + 1
                };
            }
            index++;
            continue;
        }
        if (leadingWhitespaceLength(text, tabSize) <= parentIndent) break;
        paragraphs.push(stripIndentColumns(text, parentIndent + tabSize, tabSize));
        paragraphIndexes.push(index);
        index++;
    }

    if (!paragraphs.length) return { html: '', nextIndex: index };

    const firstFence = fencedCodeInfo(paragraphs[0]);
    if (firstFence) {
        const code = [];
        let codeIndex = 1;
        for (; codeIndex < paragraphs.length; codeIndex++) {
            if (isFencedCodeClose(paragraphs[codeIndex], firstFence)) {
                const sourceIndexes = paragraphIndexes.slice(0, codeIndex + 1);
                const sourceNumbers = sourceIndexes.map(index => Number(options.sourceStartLine || 1) + index);
                const codeBlock = { code: code.join('\n'), language: firstFence.language, endLine: sourceNumbers.at(-1), closed: true };
                return {
                    html: options.editableCodeBlock?.(codeBlock, sourceNumbers[0], sourceIndexes.map(index => lines[index]), sourceNumbers) ?? renderFencedCodeBlock(codeBlock, options),
                    nextIndex: paragraphIndexes[codeIndex] + 1
                };
            }
            code.push(paragraphs[codeIndex]);
        }
        return {
            html: renderFencedCodeBlock({ code: code.join('\n'), language: firstFence.language }, options),
            nextIndex: startIndex + codeIndex
        };
    }

    const html = paragraphs
        .filter(text => String(text || '').trim())
        .map((text, index) => `<p data-markdown-list-line="${Number(options.sourceStartLine || 1) + paragraphIndexes[index]}">${options.editableListContinuation
            ? options.editableListContinuation(lines[paragraphIndexes[index]], Number(options.sourceStartLine || 1) + paragraphIndexes[index], lines[paragraphIndexes[index]].length - text.length)
            : inlineMarkdown(text.trim(), options)}</p>`)
        .join('');
    return { html, nextIndex: index };
}

function renderMarkdownListAt(lines, startIndex, indent, options = {}) {
    const firstInfo = listItemInfo(lines[startIndex], options);
    if (!firstInfo || firstInfo.indent !== indent) return null;

    const tag = firstInfo.type;
    const startAttr = tag === 'ol' && firstInfo.startNum !== 1 ? ` start="${firstInfo.startNum}"` : '';
    const markerClass = tag === 'ol' && firstInfo.marker.endsWith(')') ? ' class="md-list-parenthesis"' : '';
    const items = [];
    let index = startIndex;

    while (index < lines.length) {
        const info = listItemInfo(lines[index], options);
        if (!info || info.indent !== indent || info.type !== tag) break;

        const itemSourceLine = Number(options.sourceStartLine || 1) + index;
        let itemHtml = options.editableListItem
            ? options.editableListItem(lines[index], itemSourceLine, info)
            : info.taskChecked === null
            ? inlineMarkdown(info.content, options)
            : `${renderMarkdownTaskCheckbox(info, itemSourceLine, options.interactiveTaskLists)} ${inlineMarkdown(info.content, options)}`;
        const itemClass = info.taskChecked === null ? '' : ' class="task-list-item"';
        index++;

        while (index < lines.length) {
            const nextInfo = listItemInfo(lines[index], options);
            if (nextInfo) {
                if (nextInfo.indent > indent) {
                    const nested = renderMarkdownListAt(lines, index, nextInfo.indent, options);
                    if (!nested) break;
                    itemHtml += nested.html;
                    index = nested.nextIndex;
                    continue;
                }
                break;
            }

            const continuation = renderListContinuationParagraph(lines, index, indent, options);
            if (!continuation.html && continuation.nextIndex === index) break;
            itemHtml += continuation.html;
            index = continuation.nextIndex;
        }

        items.push(`<li${itemClass} data-markdown-list-line="${itemSourceLine}">${itemHtml}</li>`);
    }

    return { html: `<${tag}${startAttr}${markerClass}>${items.join('')}</${tag}>`, nextIndex: index };
}

function renderMarkdownListBlock(block, options = {}) {
    options = { ...options, sourceStartLine: block.startLine };
    let html = '';
    let index = 0;
    while (index < block.lines.length) {
        const info = listItemInfo(block.lines[index], options);
        if (!info) {
            index++;
            continue;
        }

        const rendered = renderMarkdownListAt(block.lines, index, info.indent, options);
        if (!rendered) {
            index++;
            continue;
        }
        html += rendered.html;
        index = rendered.nextIndex;
    }
    return html;
}

function blockContainsInlineMath(block, getLine, options = {}) {
    if (block?.kind === 'list') {
        const lines = Array.from({ length: block.endLine - block.startLine + 1 },
            (_, index) => getLine(block.startLine + index));
        if (!lines.some(containsInlineMath)) return false;
        let found = false;
        const checkInline = text => {
            found ||= containsInlineMath(text);
            return '';
        };
        // Use the same list parsing as editable preview, including nested fences.
        renderMarkdownListBlock({ startLine: block.startLine, lines }, {
            tabSize: options.tabSize,
            editableListItem: (_, __, info) => checkInline(info.content),
            editableListContinuation: checkInline,
            editableCodeBlock: () => ''
        });
        return found;
    }
    if (block?.kind !== 'paragraph' && block?.kind !== 'table') return false;
    const lineContainsMath = block.kind === 'table' ? tableRowContainsInlineMath : containsInlineMath;
    for (let line = block.startLine; line <= block.endLine; line++) {
        if (lineContainsMath(getLine(line))) return true;
    }
    return false;
}

function renderMarkdownLine(line, options = {}, lineNumber = 0) {
    const raw = String(line ?? '');
    const trimmed = raw.trim();
    if (!trimmed) return '';
    if (/^---+$|^\*\*\*+$|^___+$/.test(trimmed)) return '<hr>';
    const heading = /^(#{1,6})\s+(.*)$/.exec(raw);
    if (heading) {
        const level = heading[1].length;
        const id = markdownHeadingId(heading[2]);
        const idAttribute = id ? ` id="${escapeAttribute(id)}"` : '';
        return `<h${level}${idAttribute}>${inlineMarkdown(heading[2], options)}</h${level}>`;
    }
    const quote = /^\s*>\s?(.*)$/.exec(raw);
    if (quote) return `<blockquote>${inlineMarkdown(quote[1], options)}</blockquote>`;
    const listInfo = listItemInfo(raw, options);
    if (listInfo) {
        const startAttr = listInfo.type === 'ol' && listInfo.startNum !== 1 ? ` start="${listInfo.startNum}"` : '';
        const markerClass = listInfo.type === 'ol' && listInfo.marker.endsWith(')') ? ' class="md-list-parenthesis"' : '';
        const indentStyle = listInfo.indent > 0 ? ` style="margin-left:${Math.max(0, listInfo.indent) * 0.75}ch"` : '';
        const itemClass = listInfo.taskChecked === null ? '' : ' class="task-list-item"';
        const itemHtml = listInfo.taskChecked === null
            ? inlineMarkdown(listInfo.content, options)
            : `${renderMarkdownTaskCheckbox(listInfo, lineNumber, options.interactiveTaskLists)} ${inlineMarkdown(listInfo.content, options)}`;
        return `<${listInfo.type}${startAttr}${markerClass}${indentStyle}><li${itemClass}>${itemHtml}</li></${listInfo.type}>`;
    }
    const singleLineHtml = /^<([A-Za-z][A-Za-z0-9:-]*)(?:\s[^<>]*?)?>[\s\S]*<\/\1\s*>$/.exec(trimmed);
    if (singleLineHtml && options.allowHtml !== false) return sanitizeHtml(trimmed, options);
    return `<p>${inlineMarkdown(raw, options)}</p>`;
}

function isParagraphLine(raw, options = {}) {
    const trimmed = raw.trim();
    if (!trimmed) return false;
    if (/^---+$|^\*\*\*+$|^___+$/.test(trimmed)) return false;
    if (/^(#{1,6})\s+/.test(raw)) return false;
    if (/^\s*>\s?/.test(raw)) return false;
    if (listItemInfo(raw, options)) return false;
    if (/^<([A-Za-z][A-Za-z0-9:-]*)(?:\s[^<>]*?)?>[\s\S]*<\/\1\s*>$/.test(trimmed)) return false;
    return true;
}

function renderLine(line, mode = 'markdown', options = {}) {
    if (mode === 'html') return sanitizeHtml(line, options);
    if (mode === 'latex') return renderLatexLine(line);
    if (mode === 'aozora') return renderAozoraLine(line);
    return renderMarkdownLine(line, options);
}

function renderBlockAt(lineNumber, maxLine, getLine, options = {}) {
    const line = getLine(lineNumber);
    if (line === undefined) return null;
    const mode = options.mode || 'markdown';
    if (mode === 'latex') {
        return renderLatexBlockAt(lineNumber, maxLine, getLine);
    }
    if (mode !== 'markdown') {
        return { html: renderLine(line, mode, options), endLine: lineNumber };
    }
    const trimmed = String(line ?? '').trim();

    if (!trimmed) {
        // Editable preview needs one physical caret row per source blank line.
        // Merging the run only renames its host when Enter moves to the next line.
        if (options.editableParagraphLine) return { html: '', endLine: lineNumber };
        let endLine = lineNumber;
        for (let i = lineNumber + 1; i <= maxLine; i++) {
            const nextRaw = String(getLine(i) ?? '');
            if (!nextRaw.trim()) {
                endLine = i;
            } else {
                break;
            }
        }
        return { html: '', endLine };
    }

    if (fencedCodeInfo(line)) {
        const block = collectFencedCodeBlock(lineNumber, maxLine, getLine, options);
        if (block?.pending) {
            return block;
        }
        if (block) {
            return { html: options.editableCodeBlock?.(block, lineNumber) ?? renderFencedCodeBlock(block, options), endLine: block.endLine };
        }
    }
    if (options.allowHtml !== false && htmlBlockTagName(line)) {
        const block = collectHtmlBlock(lineNumber, maxLine, getLine);
        if (block?.pending) {
            return block;
        }
        if (block) {
            return { html: options.editableHtmlBlock?.(block, lineNumber) ?? sanitizeHtml(block.html, options), endLine: block.endLine };
        }
    }
    if (isDisplayMathFence(line)) {
        const block = collectDisplayMathBlock(lineNumber, maxLine, getLine);
        if (block?.pending) {
            return block;
        }
        if (block) {
            return { html: renderLatexLine(block.text), endLine: block.endLine };
        }
    }
    if (options.renderListsAsBlocks !== false && isMarkdownListStart(lineNumber, getLine, options)) {
        const block = collectMarkdownListBlock(lineNumber, maxLine, getLine, options);
        if (block?.pending) {
            return block;
        }
        if (block) {
            return { html: renderMarkdownListBlock(block, options), endLine: block.endLine };
        }
    }
    if (isMarkdownTableStart(lineNumber, getLine)) {
        const block = collectMarkdownTableBlock(lineNumber, maxLine, getLine);
        if (block?.pending) {
            return block;
        }
        if (block) {
            return { html: renderMarkdownTableBlock(block, options), endLine: block.endLine };
        }
    }

    if (isParagraphLine(line, options)) {
        if (paragraphRunExceedsMergeLimit(lineNumber, maxLine, getLine, options)) {
            return { html: renderMarkdownLine(line, options), endLine: lineNumber };
        }

        const paragraphLimit = maxMergedParagraphLines(options);
        let endLine = lineNumber;
        const paragraphLines = [line];
        for (let i = lineNumber + 1; i <= maxLine; i++) {
            const nextLine = getLine(i);
            if (nextLine === undefined) break;
            if (!String(nextLine ?? '').trim()) break;
            if (fencedCodeInfo(nextLine)) break;
            if (htmlBlockTagName(nextLine)) break;
            if (isDisplayMathFence(nextLine)) break;
            if (options.renderListsAsBlocks !== false && isMarkdownListStart(i, getLine, options)) break;
            if (isMarkdownTableStart(i, getLine)) break;
            if (!isParagraphLine(nextLine, options)) break;
            if (paragraphLines.length >= paragraphLimit) {
                return { html: renderMarkdownLine(line, options), endLine: lineNumber };
            }
            paragraphLines.push(nextLine);
            endLine = i;
        }
        const innerHtml = paragraphLines.map((l, index) => options.editableParagraphLine
            ? options.editableParagraphLine(l, lineNumber + index)
            : `<span data-markdown-paragraph-line="${lineNumber + index}">${inlineMarkdown(l, options)}</span>`).join('<br>');
        return { html: `<p>${innerHtml}</p>`, endLine };
    }

    return { html: renderMarkdownLine(line, options, lineNumber), endLine: lineNumber };
}

function renderPreviewLineAt(lineNumber, maxLine, getLine, options = {}, skipUntilRef = { val: 0 }) {
    const rangeEnd = Number(options.rangeEnd || lineNumber);
    const line = getLine(lineNumber);
    if (line === undefined) {
        return { pending: true, extendRangeEnd: rangeEnd };
    }

    if (lineNumber <= skipUntilRef.val) {
        return {
            html: '',
            skipped: true,
            extraClass: 'skipped',
            extendRangeEnd: rangeEnd
        };
    }

    const block = renderBlockAt(lineNumber, maxLine, getLine, options);
    if (block?.pending) {
        return {
            pending: true,
            extendRangeEnd: Math.max(rangeEnd, block.extendRangeEnd || block.endLine || lineNumber)
        };
    }

    const sourceLine = Number(options.sourceLine || 0);
    if (sourceLine > 0 && block && sourceLine >= lineNumber && sourceLine <= block.endLine) {
        return {
            html: '',
            source: true,
            skipped: false,
            endLine: lineNumber,
            extendRangeEnd: rangeEnd
        };
    }

    const rendered = block ? block.html : renderLine(line || '', options.mode || 'markdown', options);
    const endLine = block?.endLine || lineNumber;
    const newSkip = Math.max(skipUntilRef.val, endLine);
    skipUntilRef.val = newSkip;

    return {
        html: rendered,
        source: false,
        skipped: false,
        empty: !rendered,
        extraClass: rendered === '' ? 'empty' : '',
        endLine,
        extendRangeEnd: Math.max(rangeEnd, newSkip),
        activeInside: false
    };
}

function renderPreviewLineRange(startLine, endLine, maxLine, getLine, options = {}) {
    const results = [];
    const skipRef = { val: Number(options.skipUntil || 0) };
    let rangeEnd = endLine;

    for (let lineNumber = startLine; lineNumber <= rangeEnd; lineNumber++) {
        const result = renderPreviewLineAt(
            lineNumber,
            maxLine,
            getLine,
            { ...options, rangeEnd },
            skipRef);

        if (result.extendRangeEnd > rangeEnd) {
            rangeEnd = result.extendRangeEnd;
        }

        results.push({ lineNumber, ...result });
    }

    return { results, endLine: rangeEnd, skipUntil: skipRef.val };
}

let mermaidCounter = 0;
async function renderMermaidBlocks(root, onRendered) {
    if (!root) return;
    const blocks = root.querySelectorAll('.mermaid-block:not(.rendered)');
    if (blocks.length === 0) return;
    const renderer = diagramRenderer;
    const revision = diagramRevision;
    for (const block of blocks) {
        if (revision !== diagramRevision) return;
        if (block.classList.contains('rendering') || block.classList.contains('rendered')) continue;
        block.classList.add('rendering');
        const token = Symbol();
        block.diagramRenderToken = token;
        const code = block.dataset.code || '';
        const id = `mermaid-svg-${++mermaidCounter}`;
        try {
            const engine = await ensureDiagramRenderer(renderer);
            if (revision !== diagramRevision || block.diagramRenderToken !== token) continue;
            const style = renderer === 'pele' ? getComputedStyle(block) : null;
            const { svg } = renderer === 'pele'
                ? engine.render(code, {
                    idPrefix: id,
                    fontFamily: style.fontFamily,
                    fontSize: parseFloat(style.fontSize) || 15,
                    maxWidth: block.clientWidth || undefined
                })
                : await engine.render(id, code);
            if (revision !== diagramRevision || block.diagramRenderToken !== token) continue;
            block.innerHTML = svg;
            block.classList.remove('rendering');
            block.classList.add('rendered');
            if (renderer === 'mermaid') mermaidCache.set(code, svg);
            if (typeof onRendered === 'function') onRendered();
        } catch (err) {
            if (revision !== diagramRevision || block.diagramRenderToken !== token) continue;
            block.innerHTML = `<pre class="mermaid-error">${escapeHtml(err?.message || err)}</pre>`;
            block.classList.remove('rendering');
            block.classList.add('rendered');
            document.getElementById(id)?.remove();
            if (typeof onRendered === 'function') onRendered();
        }
    }
}

function initializeMermaid(theme = diagramTheme) {
    mermaidCache.clear();
    if (typeof mermaid !== 'undefined') {
        mermaid.initialize({
            startOnLoad: false,
            securityLevel: strictDiagrams ? 'strict' : 'loose',
            theme: String(theme || '').toLowerCase() === 'light' ? 'default' : 'dark'
        });
    }
}

function isRenderedCodeFence(language) {
    return isChartFence(language) || ['math', 'latex', 'mermaid', 'svg'].includes(language?.toLowerCase());
}

function renderPreviewEmbeds(root, onRendered, chartOptions) {
    return Promise.all([
        renderMermaidBlocks(root, onRendered),
        renderChartBlocks(root, onRendered, chartOptions)
    ]);
}

export {
    blockContainsInlineMath,
    configureDiagramRenderer,
    containsInlineMath,
    ensureDiagramRenderer,
    escapeAttribute,
    escapeHtml,
    fencedCodeInfo,
    isFencedCodeClose,
    findEditablePreviewBlockContaining,
    initializeMermaid,
    inlineMarkdown,
    isChartFence,
    isRenderedCodeFence,
    listItemInfo,
    markdownHeadingId,
    renderBlockAt,
    renderLatex,
    renderLatexLine,
    renderLine,
    renderMarkdownLine,
    renderMarkdownTaskCheckbox,
    renderMarkdownSvgFile,
    renderMermaidBlocks,
    renderPreviewEmbeds,
    renderPreviewLineAt,
    renderPreviewLineRange,
    sanitizeHtml,
    tableRowContainsInlineMath
};
