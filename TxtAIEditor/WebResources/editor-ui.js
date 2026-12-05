import { scrollContainer, viewport } from './editor-dom.js';
import {
    configureEditorCoreRuntime,
    hexEditorMode,
    imeController,
    lineAt,
    lineTop,
    post,
    queueRender,
    requestLines,
    revealFoldedLine,
    searchController,
    setupVirtualHeight,
    state,
    usesCompressedScroll,
    visualScrollDeltaToScrollTopDelta,
    viewportController
} from './editor-core.js';
const {
    configureDiagramRenderer,
    ensureDiagramRenderer,
    fencedCodeInfo,
    findEditablePreviewBlockContaining,
    inlineMarkdown,
    isFencedCodeClose,
    listItemInfo,
    markdownHeadingId,
    renderPreviewEmbeds,
    renderPreviewLineAt
} = await import(`./markdown-preview-renderer.js?v=${encodeURIComponent(window.__TxtAIEditorVersion || Date.now())}`);
import {
    drawEditableSelectionOverlays,
    hasCustomSelection,
    normalizeSelection
} from './editor-selection.js';
import {
    focusImeBypassTextarea,
    getCaretOffset,
    isLineInColumnComposition,
    setCaret
} from './editor-commands.js';
import { createFindReplaceController } from './editor-find-replace.js';
import { createEditorRenderer } from './editor-renderer.js';
import { bindEditorEvents } from './editor-events.js';
import { createHostMessageHandler } from './editor-host-messages.js';
import { createLivePreviewPositionResolver } from './editor-live-preview-position.js';
import { caretRectForOffset } from './editor-caret.js';
import { bindPrintSupport } from './editor-print.js';

const renderer = createEditorRenderer({
    findEditablePreviewBlockContaining,
    getCaretOffset,
    renderPreviewEmbeds,
    renderPreviewLineAt,
    setCaret
});

const previewDependencyVersion = encodeURIComponent(window.__TxtAIEditorVersion || Date.now());
let previewDependencyPromise = null;

function ensurePreviewStylesheet() {
    if (document.querySelector('link[data-editor-preview-dependency="katex"]')) {
        return;
    }

    const link = document.createElement('link');
    link.rel = 'stylesheet';
    link.href = `katex/katex.min.css?v=${previewDependencyVersion}`;
    link.dataset.editorPreviewDependency = 'katex';
    document.head.appendChild(link);
}

function loadPreviewScript(name, source, globalName) {
    if (window[globalName]) {
        return Promise.resolve();
    }

    const existing = document.querySelector(`script[data-editor-preview-dependency="${name}"]`);
    if (existing) {
        return new Promise((resolve, reject) => {
            existing.addEventListener('load', resolve, { once: true });
            existing.addEventListener('error', reject, { once: true });
        });
    }

    return new Promise((resolve, reject) => {
        const script = document.createElement('script');
        script.src = `${source}?v=${previewDependencyVersion}`;
        script.dataset.editorPreviewDependency = name;
        script.addEventListener('load', resolve, { once: true });
        script.addEventListener('error', () => {
            script.remove();
            reject(new Error(`Failed to load ${source}`));
        }, { once: true });
        document.head.appendChild(script);
    });
}

function ensureInlinePreviewDependencies() {
    if (previewDependencyPromise) {
        return previewDependencyPromise;
    }

    ensurePreviewStylesheet();
    previewDependencyPromise = Promise.all([
        loadPreviewScript('katex', 'katex/katex.min.js', 'katex'),
        ensureDiagramRenderer()
    ]).then(() => {
        viewportController.invalidateRenderRange();
        queueRender(true);
    }).catch(error => {
        previewDependencyPromise = null;
        console.error('Failed to load inline preview dependencies:', error);
    });

    return previewDependencyPromise;
}

const {
    clearPendingInlineLivePreviewFocus,
    focusLineWithRetry,
    render
} = renderer;

configureEditorCoreRuntime({
    configureDiagramRenderer,
    drawEditableSelectionOverlays,
    focusImeBypassTextarea,
    focusLine: focusLineWithRetry,
    getCaretOffset,
    hasCustomSelection,
    isLineInColumnComposition,
    normalizeSelection,
    render
});

bindPrintSupport(ensureInlinePreviewDependencies);

const findReplaceController = createFindReplaceController({ revealLine });
const { openFindPanel } = findReplaceController;
const getPreciseLivePreviewPosition = createLivePreviewPositionResolver({
    findEditablePreviewBlockContaining,
    inlineMarkdown,
    listItemInfo
});

const MARKDOWN_FRAGMENT_SCAN_BATCH_SIZE = 512;
let pendingMarkdownFragment = null;

const editorEvents = bindEditorEvents({
    findReplaceController,
    openFindPanel,
    getPreciseLivePreviewPosition,
    renderer,
    jumpToMarkdownFragment
});

const handleCsharpMessage = createHostMessageHandler({
    revealLine,
    revealHexOffset,
    openFindPanel,
    suppressNativePaste: editorEvents.suppressNativePaste,
    syncHostScroll: editorEvents.syncHostScroll,
    findEditablePreviewBlockContaining,
    clearPendingInlineLivePreviewFocus,
    ensureInlinePreviewDependencies,
    handleBackspaceKeyState: editorEvents.handleBackspaceKeyState,
    handleOpenableHoverResult: editorEvents.handleOpenableHoverResult,
    resumeMarkdownFragmentNavigation
});

function jumpToMarkdownFragment(fragment) {
    pendingMarkdownFragment = null;
    let id;
    try {
        id = decodeURIComponent(fragment);
    } catch {
        return;
    }
    if (!id) {
        revealLine(1, 0, 0, '', true);
        return;
    }
    pendingMarkdownFragment = { id, line: 1, fence: null, version: state.documentVersion };
    resumeMarkdownFragmentNavigation();
}

function resumeMarkdownFragmentNavigation(receivedStart) {
    const pending = pendingMarkdownFragment;
    if (!pending) return;
    if (!state.inlineLivePreviewEnabled || imeController.isCompositionActive ||
        pending.version !== state.documentVersion) {
        pendingMarkdownFragment = null;
        return;
    }

    // Heading rows can be outside both the viewport and the document cache.
    for (; pending.line <= state.lineCount; pending.line++) {
        const text = state.cache.get(pending.line);
        if (text === undefined) {
            if (receivedStart === undefined) {
                requestLines(pending.line, Math.min(MARKDOWN_FRAGMENT_SCAN_BATCH_SIZE, state.lineCount - pending.line + 1));
            } else if (receivedStart === pending.line) {
                pendingMarkdownFragment = null;
            }
            return;
        }
        receivedStart = undefined;
        if (pending.fence) {
            if (isFencedCodeClose(text, pending.fence)) pending.fence = null;
            continue;
        }
        pending.fence = fencedCodeInfo(text);
        if (pending.fence) continue;
        const heading = /^ {0,3}#{1,6}[ \t]+(.*)$/.exec(text);
        if (heading && markdownHeadingId(heading[1]) === pending.id) {
            pendingMarkdownFragment = null;
            revealLine(pending.line, 0, 0, '', true);
            return;
        }
    }
    pendingMarkdownFragment = null;
}

const REVEAL_SCROLL_TOLERANCE = 1;
const REVEAL_HORIZONTAL_MARGIN = 24;
const REVEAL_SCROLL_RETRY_DELAY_MS = 40;
const REVEAL_SCROLL_MAX_RETRIES = 8;
const HEX_BYTES_PER_ROW = 16;
const HEX_WIDE_LINE_COUNT_THRESHOLD = 268435457;
let revealScrollToken = 0;

function maxScrollTop() {
    return Math.max(0, scrollContainer.scrollHeight - scrollContainer.clientHeight);
}

function clampScrollTop(value) {
    return Math.min(maxScrollTop(), Math.max(0, Number(value || 0)));
}

function centeredScrollTopForLine(lineNumber) {
    if (state.language === 'hex' || usesCompressedScroll()) {
        const visibleRows = Math.max(1, Math.floor(scrollContainer.clientHeight / viewportController.lineHeight));
        const firstLine = Math.max(1, Number(lineNumber || 1) - Math.floor(visibleRows / 2));
        return clampScrollTop(lineTop(firstLine));
    }

    if (state.inlineLivePreviewEnabled) {
        const target = renderedLineTarget(lineNumber, false);
        if (target) return centeredScrollTopForRect(target.rect);

        // Covered source lines have zero height: their lineTop points past the
        // owning preview block. Start at the owner until its DOM is available.
        const block = findEditablePreviewBlockContaining(lineNumber, state.lineCount,
            line => state.cache.get(line), { tabSize: state.tabSize || 4 });
        lineNumber = block?.startLine ?? lineNumber;
    }

    return clampScrollTop(lineTop(lineNumber) - Math.floor(scrollContainer.clientHeight / 2));
}

function renderedLineTarget(lineNumber, useActiveMatch = true) {
    let row = viewport.querySelector(`.line-row[data-line="${lineNumber}"]`);
    if (!state.inlineLivePreviewEnabled) {
        return row ? { row, element: row, rect: row.getBoundingClientRect() } : null;
    }

    let sourceElement = viewport.querySelector(`.line-text[data-line="${lineNumber}"]`);
    if (!sourceElement || sourceElement.closest('.line-row')?.classList.contains('live-preview-skipped')) {
        sourceElement = viewport.querySelector(`[data-markdown-paragraph-line="${lineNumber}"], ` +
            `[data-markdown-list-line="${lineNumber}"]`);
    }
    const sourceRow = sourceElement?.closest('.line-row');
    if (sourceRow && !sourceRow.classList.contains('live-preview-skipped')) row = sourceRow;
    if (!row || row.classList.contains('live-preview-skipped')) {
        row = [...viewport.querySelectorAll('.line-row[data-preview-end-line]')].find(candidate =>
            !candidate.classList.contains('live-preview-skipped') &&
            Number(candidate.dataset.line) <= lineNumber &&
            Number(candidate.dataset.previewEndLine) >= lineNumber);
    }
    if (!row) return null;

    const element = sourceRow === row ? sourceElement : row;
    const activeMatch = useActiveMatch && searchController.activeMatch?.lineNumber === lineNumber
        ? element.querySelector('mark.active-match') : null;
    let rect = activeMatch?.getBoundingClientRect();
    if (!rect?.height && element.matches('.line-text')) {
        rect = caretRectForOffset(element, Math.max(0, state.currentColumn - 1));
    }
    if (!rect?.height) rect = element.getBoundingClientRect();
    if (!rect.height) rect = row.getBoundingClientRect();
    return { row, element, rect };
}

function centeredScrollTopForRect(rect) {
    const containerRect = scrollContainer.getBoundingClientRect();
    const margin = Math.max(0, Math.floor((scrollContainer.clientHeight - rect.height) / 2));
    const visualDelta = rect.top - containerRect.top - margin;
    return clampScrollTop(scrollContainer.scrollTop + visualScrollDeltaToScrollTopDelta(visualDelta));
}

function postEditorScroll(scrollTop = scrollContainer.scrollTop) {
    if (!state.scrollSyncEnabled) return;

    const firstVisible = lineAt(scrollTop);
    post({
        type: 'editorScroll',
        firstLine: firstVisible,
        offset: scrollTop - lineTop(firstVisible)
    });
}

function alignActiveSearchMatchHorizontally(row) {
    if (state.wordWrap || !searchController.activeMatch) return false;

    const activeMatch = row.querySelector('mark.active-match');
    if (!activeMatch) return false;

    const matchRect = activeMatch.getBoundingClientRect();
    const containerRect = scrollContainer.getBoundingClientRect();
    const leftLimit = containerRect.left + REVEAL_HORIZONTAL_MARGIN;
    const rightLimit = containerRect.left + scrollContainer.clientWidth - REVEAL_HORIZONTAL_MARGIN;
    const availableWidth = Math.max(0, rightLimit - leftLimit);
    let scrollDelta = 0;

    if (matchRect.width > availableWidth) {
        scrollDelta = matchRect.left - leftLimit;
    } else if (matchRect.right > rightLimit) {
        scrollDelta = matchRect.right - rightLimit;
    } else if (matchRect.left < leftLimit) {
        scrollDelta = matchRect.left - leftLimit;
    }

    const maxScrollLeft = Math.max(0, scrollContainer.scrollWidth - scrollContainer.clientWidth);
    const nextScrollLeft = Math.min(
        maxScrollLeft,
        Math.max(0, scrollContainer.scrollLeft + scrollDelta));
    const adjusted = Math.abs(scrollContainer.scrollLeft - nextScrollLeft) > REVEAL_SCROLL_TOLERANCE;
    if (adjusted) {
        scrollContainer.scrollLeft = nextScrollLeft;
    }
    return adjusted;
}

function alignRenderedLineInView(lineNumber) {
    const target = renderedLineTarget(lineNumber);
    if (!target) {
        return { found: false, adjusted: false, loading: false };
    }

    const { row, element, rect } = target;
    const nextScrollTop = centeredScrollTopForRect(rect);
    const verticallyAdjusted = Math.abs(scrollContainer.scrollTop - nextScrollTop) > REVEAL_SCROLL_TOLERANCE;

    if (verticallyAdjusted) {
        editorEvents.beginProgrammaticScroll(nextScrollTop);
        postEditorScroll(nextScrollTop);
    }

    const horizontallyAdjusted = alignActiveSearchMatchHorizontally(element);

    return {
        found: true,
        adjusted: verticallyAdjusted || horizontallyAdjusted,
        loading: !!row.querySelector('.line-text.loading')
    };
}

function scheduleRevealLineAlignment(lineNumber, token, retries = REVEAL_SCROLL_MAX_RETRIES) {
    requestAnimationFrame(() => {
        if (token !== revealScrollToken) return;

        const result = alignRenderedLineInView(lineNumber);
        if (retries > 0 && (!result.found || result.adjusted || result.loading)) {
            setTimeout(
                () => scheduleRevealLineAlignment(lineNumber, token, retries - 1),
                REVEAL_SCROLL_RETRY_DELAY_MS);
        }
    });
}

function revealLine(lineNumber, indexOfMatch = 0, matchLength = 0, query = '', preventFocus = false) {
    const safeLine = Math.min(Math.max(1, Number(lineNumber || 1)), state.lineCount);
    revealFoldedLine(safeLine);
    state.currentLine = safeLine;
    state.currentColumn = Math.max(1, Number(indexOfMatch || 0) + 1);
    searchController.activeMatch = query
        ? { lineNumber: safeLine, indexOfMatch, matchLength, query }
        : null;

    const targetScrollTop = centeredScrollTopForLine(safeLine);
    editorEvents.beginProgrammaticScroll(targetScrollTop);
    postEditorScroll();

    requestLines(
        Math.max(1, safeLine - viewportController.overscan),
        viewportController.overscan * 2 + 1);
    queueRender(true);
    scheduleRevealLineAlignment(safeLine, ++revealScrollToken);
    if (!preventFocus && state.language !== 'hex') {
        focusLineWithRetry(safeLine, Math.max(0, indexOfMatch || 0));
    }
}

function revealHexOffset(offset) {
    const safeOffset = Math.max(0, Math.floor(Number(offset || 0)));
    const lineNumber = Math.min(state.lineCount, Math.floor(safeOffset / HEX_BYTES_PER_ROW) + 2);
    const byteIndex = safeOffset % HEX_BYTES_PER_ROW;
    const column = hexColumnForByteIndex(byteIndex);

    hexEditorMode.clearSelection();
    hexEditorMode.setSelectionAnchor(safeOffset);
    hexEditorMode.setCursor(safeOffset);
    state.currentLine = lineNumber;
    state.currentColumn = column + 1;

    revealLine(lineNumber, column, 0, '', true);
    queueRender(true);
    post({ type: 'cursorChanged', line: state.currentLine, column: state.currentColumn });
    post({ type: 'selectionResult', text: '', startLine: 0, endLine: 0, hexOffset: null, hexLength: 0 });
}

function hexColumnForByteIndex(byteIndex) {
    const offsetWidth = state.lineCount > HEX_WIDE_LINE_COUNT_THRESHOLD ? 16 : 8;
    const safeByteIndex = Math.max(0, Math.min(Number(byteIndex || 0), HEX_BYTES_PER_ROW - 1));
    return offsetWidth + 2 + (safeByteIndex * 3) + (safeByteIndex >= 8 ? 1 : 0);
}

if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', event => {
        const msg = typeof event.data === 'string' ? JSON.parse(event.data) : event.data;
        handleCsharpMessage(msg);
    });
}

setupVirtualHeight();
post({ type: 'ready', virtualized: true });
