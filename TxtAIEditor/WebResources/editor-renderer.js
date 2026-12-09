import { csvFormulaInput, scrollContainer, viewport } from './editor-dom.js';
import {
    MAX_RENDER_CHARS,
    csvTableMode,
    escapeHtml,
    foldingController,
    imeController,
    lineAt,
    measureRenderedRows,
    preserveScrollTop,
    queueRender,
    requestMissingLines,
    requestFoldingLines,
    searchController,
    selectionController,
    state,
    syncFolding,
    setupVirtualHeight,
    syncCustomSelectionClass,
    trimHexCacheToRange,
    totalVirtualHeight,
    usesFullDocumentRender,
    visibleRange,
    viewportController,
    viewportTopForLine
} from './editor-core.js';
import {
    renderLineContent,
    shouldSkipLineSyntaxHighlighting,
    wrapPreviewHtmlSearchMatches
} from './editor-highlighter.js';
import {
    drawEditableSelectionOverlays,
    hasCustomSelection,
    selectionBoundsForLine
} from './editor-selection.js';
import {
    isJsonCsvTableMode,
    prepareCsvTableRenderModel,
    renderCsvTableRows,
    restoreCsvFocusAfterRender
} from './editor-csv-table.js';
import { isPointOnScrollContainerScrollbar, revealPendingInputCaret } from './editor-caret.js';
import { createFullHtmlLivePreviewRenderer } from './editor-html-live-preview.js';
import { renderEditableMarkdownLine, renderGroupedEditableMarkdown, usesMarkdownPreviewEditing, usesMarkdownTableEditing } from './editor-markdown-preview-edit.js';
import { blockContainsInlineMath, containsInlineMath, isChartFence, isRenderedCodeFence, tableRowContainsInlineMath } from './markdown-preview-renderer.js';
import { syncMarkdownTableUi } from './editor-markdown-table-ui.js';
import { syncMarkdownListLineNumbers } from './editor-markdown-list-gutter.js';
import { livePreviewLayoutRange, patchLivePreviewRows } from './editor-live-preview-render-state.js';

function createEditorRenderer({
    findEditablePreviewBlockContaining,
    getCaretOffset,
    renderPreviewEmbeds,
    renderPreviewLineAt,
    setCaret
}) {
    let hoveredLineNumber = 0;
    let lastPointerClientX = null;
    let lastPointerClientY = null;
    let pendingInlineLivePreviewFocus = null;
    let inlineLivePreviewFocusSeq = 0;
    let inlineLivePreviewScrollSeq = 0;
    let hexStickyHeader = null;
    let horizontalOverflowFrame = 0;
    const livePreviewProcessedImages = new Set();
    const livePreviewFailedImages = new Set();
    let lastPreviewPaint = null;
    let livePreviewLayout = null;
    const livePreviewRowMarkup = new WeakMap();
    const fullHtmlLivePreview = createFullHtmlLivePreviewRenderer();

    // Deferred focus restoration belongs to one click. A subsequent gesture
    // must not be pulled back by that click's animation frame or timer.
    const cancelInlineLivePreviewScrollRestore = () => { inlineLivePreviewScrollSeq++; };
    document.addEventListener('pointerdown', cancelInlineLivePreviewScrollRestore, true);
    document.addEventListener('wheel', cancelInlineLivePreviewScrollRestore, { capture: true, passive: true });
    document.addEventListener('keydown', cancelInlineLivePreviewScrollRestore, true);
    document.addEventListener('compositionstart', cancelInlineLivePreviewScrollRestore, true);

    function ensureHexStickyHeader() {
        if (hexStickyHeader && hexStickyHeader.isConnected) {
            return hexStickyHeader;
        }

        hexStickyHeader = document.createElement('div');
        hexStickyHeader.id = 'hex-sticky-header';
        hexStickyHeader.className = 'line-row hex-sticky-header';
        hexStickyHeader.dataset.line = '1';
        hexStickyHeader.hidden = true;
        hexStickyHeader.innerHTML =
            '<div class="line-number">1</div>' +
            '<div class="line-text" contenteditable="false" spellcheck="false" data-line="1"></div>';
        scrollContainer.insertBefore(hexStickyHeader, scrollContainer.firstElementChild);
        return hexStickyHeader;
    }

    function updateHexStickyHeader() {
        const header = ensureHexStickyHeader();
        const isHexView = state.language === 'hex';
        header.hidden = !isHexView;
        if (!isHexView) {
            return;
        }

        const textElement = header.querySelector('.line-text');
        const headerText = state.cache.get(1);
        if (headerText === undefined) {
            textElement.textContent = '';
            requestMissingLines(1, 1);
            return;
        }

        textElement.innerHTML = renderLineContent(1, headerText);
    }

    function syncHorizontalOverflow() {
        if (horizontalOverflowFrame) {
            cancelAnimationFrame(horizontalOverflowFrame);
        }

        horizontalOverflowFrame = requestAnimationFrame(() => {
            horizontalOverflowFrame = 0;
            const contentWidth = Math.ceil(Math.max(
                viewport.scrollWidth || 0,
                viewport.getBoundingClientRect().width || 0,
                hexStickyHeader && !hexStickyHeader.hidden ? hexStickyHeader.scrollWidth || 0 : 0));
            const hasOverflow = contentWidth > Math.ceil(scrollContainer.clientWidth) + 1;
            document.body.classList.toggle('no-horizontal-overflow', !hasOverflow);
            if (!hasOverflow && scrollContainer.scrollLeft !== 0) {
                scrollContainer.scrollLeft = 0;
            }
        });
    }

    function setHoveredLineNumber(lineNumber) {
        const nextLineNumber = Math.max(0, Number(lineNumber || 0));
        if (hoveredLineNumber === nextLineNumber) return;

        if (hoveredLineNumber > 0) {
            viewport
                .querySelector(`.line-row.hovered-row[data-line="${hoveredLineNumber}"]`)
                ?.classList.remove('hovered-row');
        }

        hoveredLineNumber = nextLineNumber;
        if (hoveredLineNumber > 0) {
            viewport
                .querySelector(`.line-row[data-line="${hoveredLineNumber}"]`)
                ?.classList.add('hovered-row');
        }
    }

    function lineNumberFromPointerCoordinates(clientX, clientY) {
        if (!Number.isFinite(clientX) || !Number.isFinite(clientY)) return 0;

        const containerRect = scrollContainer.getBoundingClientRect();
        const isInsideContainer =
            clientX >= containerRect.left &&
            clientX <= containerRect.right &&
            clientY >= containerRect.top &&
            clientY <= containerRect.bottom;
        if (!isInsideContainer) return 0;
        if (isPointOnScrollContainerScrollbar(clientX, clientY)) return 0;

        const hit = document.elementFromPoint(clientX, clientY);
        const row = hit?.closest?.('.line-row');
        if (row && viewport.contains(row)) {
            return Number(row.dataset.line || 0);
        }

        return lineAt(scrollContainer.scrollTop + clientY - containerRect.top);
    }

    function updateHoveredLineFromPointer(event) {
        lastPointerClientX = event.clientX;
        lastPointerClientY = event.clientY;
        setHoveredLineNumber(lineNumberFromPointerCoordinates(event.clientX, event.clientY));
    }

    function updateHoveredLineFromCoordinates(clientX, clientY) {
        lastPointerClientX = clientX;
        lastPointerClientY = clientY;
        setHoveredLineNumber(lineNumberFromPointerCoordinates(clientX, clientY));
    }

    function refreshHoveredLineFromLastPointer() {
        if (lastPointerClientX === null || lastPointerClientY === null) return;
        setHoveredLineNumber(lineNumberFromPointerCoordinates(lastPointerClientX, lastPointerClientY));
    }

    function render() {
        if (!state.initialized) return;
        if (usesMarkdownPreviewEditing(state) && state.markdownPreviewPointerActive && !selectionController.isSelecting) return;

        const printContainer = document.getElementById('print-container');
        if (printContainer && printContainer.style.display === 'block') {
            return;
        }

        // Replacing viewport.innerHTML disconnects the active contenteditable,
        // even when the composing row is inserted back immediately afterwards.
        // WebView2 treats that disconnect as an IME commit boundary and Korean
        // syllables can be committed as separate jamo. Defer every DOM render
        // until compositionend instead of trying to detach/preserve the row.
        const composingTable = usesMarkdownTableEditing(state) && imeController.compositionLine &&
            viewport.querySelector(`.line-text[data-line="${imeController.compositionLine}"]`)?.dataset.markdownPreviewLine === 'table';
        const preserveComposition = (usesMarkdownPreviewEditing(state) || composingTable) && imeController.isComposing &&
            !imeController.rangeComposition && !imeController.columnComposition;
        if (((imeController.isComposing && imeController.compositionLine) && !preserveComposition) || imeController.rangeComposition) {
            return;
        }

        if (!preserveComposition && syncFolding()) setupVirtualHeight();

        if (fullHtmlLivePreview.renderIfActive()) {
            return;
        }

        syncCustomSelectionClass();
        updateHexStickyHeader();

        const csvTableLineCount = csvTableMode.isEnabled ? prepareCsvTableRenderModel() : 0;
        const renderFullDocument = usesFullDocumentRender();
        const range = visibleRange();
        const firstVisibleLine = lineAt(scrollContainer.scrollTop);
        const lastVisibleLine = lineAt(
            scrollContainer.scrollTop + Math.max(scrollContainer.clientHeight, viewportController.lineHeight));
        const previewBlockOptions = { tabSize: state.tabSize || 4,
            blockContextCache: { code: new Map(), math: new Map() },
            outermostList: true };
        livePreviewLayout = state.inlineLivePreviewEnabled
            ? livePreviewLayoutRange(livePreviewLayout, firstVisibleLine, lastVisibleLine, state.lineCount,
                `${state.language}:${state.lineCount}:${scrollContainer.clientWidth}:${scrollContainer.clientHeight}:${state.wordWrap}:${foldingController.version}`)
            : null;
        const livePreviewLayoutStart = livePreviewLayout?.start ?? range.start;
        const livePreviewLayoutEnd = livePreviewLayout?.end ?? range.end;
        const livePreviewContextLines = state.inlineLivePreviewEnabled ? 120 : 0;
        let renderStart = Math.max(1, livePreviewLayoutStart - livePreviewContextLines);
        let renderEnd = livePreviewLayoutEnd;
        if (usesMarkdownPreviewEditing(state) || usesMarkdownTableEditing(state)) {
            const containingBlock = findEditablePreviewBlockContaining(renderStart, state.lineCount,
                line => state.cache.get(line), previewBlockOptions);
            if (containingBlock && (usesMarkdownPreviewEditing(state) && ['list', 'table', 'paragraph', 'code'].includes(containingBlock.kind) || containingBlock.kind === 'table')) {
                renderStart = containingBlock.startLine;
            }
        }
        if (csvTableMode.isEnabled) {
            const csvOverscan = 30;
            const firstVisibleCsvLine = lineAt(scrollContainer.scrollTop);
            const lastVisibleCsvLine = lineAt(
                scrollContainer.scrollTop + Math.max(scrollContainer.clientHeight, viewportController.lineHeight));
            renderStart = Math.max(1, firstVisibleCsvLine - csvOverscan);
            renderEnd = Math.min(Math.max(1, csvTableLineCount || state.lineCount), lastVisibleCsvLine + csvOverscan);
        }
        const activeEl = document.activeElement?.closest?.('.line-text');
        // Split view의 비활성 WebView도 마지막 document.activeElement를 계속 보존한다.
        // 실제 창 포커스까지 확인하지 않으면 동기화 렌더가 비활성 pane에서 focus()를
        // 호출해 활성 pane의 Windows IME 컨텍스트와 다음 한글 자소를 빼앗는다.
        const isFocused = document.hasFocus() &&
            activeEl && activeEl.closest('.line-text') &&
            activeEl.getAttribute('contenteditable') === 'true';
        const activeLine = isFocused ? Number(activeEl.dataset.line) : null;
        const activeCaret = isFocused ? getCaretOffset(activeEl) : 0;
        const getCachedLine = lineNumber => state.cache.has(lineNumber) ? state.cache.get(lineNumber) : undefined;
        const editInPreview = usesMarkdownPreviewEditing(state);
        const editTables = usesMarkdownTableEditing(state);
        const inlineMathByBlock = new Map();
        const hasInlineMathInBlock = block => {
            if (!['paragraph', 'list', 'table'].includes(block?.kind)) return false;
            const key = `${block.kind}:${block.startLine}:${block.endLine}`;
            if (!inlineMathByBlock.has(key)) {
                inlineMathByBlock.set(key, blockContainsInlineMath(block, getCachedLine, previewBlockOptions));
            }
            return inlineMathByBlock.get(key);
        };
        const preservePointerPaint = editInPreview && state.markdownPreviewPointerActive && lastPreviewPaint &&
            lastPreviewPaint.scrollTop === scrollContainer.scrollTop &&
            lastPreviewPaint.scrollLeft === scrollContainer.scrollLeft &&
            lastPreviewPaint.width === scrollContainer.clientWidth &&
            lastPreviewPaint.height === scrollContainer.clientHeight &&
            lastPreviewPaint.revision === state.cache.revision;
        // Typing a formula into an editable list item, paragraph or table switches
        // it to source editing. Keep the caret on that line through the switch.
        if (isFocused && !preserveComposition) {
            const kind = activeEl.dataset.markdownPreviewLine;
            const activeText = getCachedLine(activeLine);
            if (kind === 'table' ? editTables && tableRowContainsInlineMath(activeText)
                : editInPreview && ['paragraph', 'list', 'continuation'].includes(kind) && containsInlineMath(activeText)) {
                state.inlineLivePreviewSourceLine = activeLine;
            }
        }
        const requestedSourceLine = state.inlineLivePreviewEnabled
            ? (state.inlineLivePreviewSourceLine || 0)
            : 0;
        const hasEditingLineInSourceBlock = containsInlineLivePreviewBlockLine(
            state.inlineLivePreviewEditableBlock,
            state.editingLine);
        const hasSourceFocus = requestedSourceLine > 0 &&
            ((isFocused &&
                (activeLine === requestedSourceLine ||
                    containsInlineLivePreviewBlockLine(state.inlineLivePreviewEditableBlock, activeLine))) ||
                state.editingLine === requestedSourceLine ||
                hasEditingLineInSourceBlock ||
                pendingInlineLivePreviewFocus?.line === requestedSourceLine);
        const sourceLine = hasSourceFocus ? requestedSourceLine : 0;
        if (requestedSourceLine && !sourceLine) {
            state.inlineLivePreviewSourceLine = null;
            state.inlineLivePreviewEditableBlock = null;
        }
        const editablePreviewBlock = state.inlineLivePreviewEnabled && sourceLine
            ? editablePreviewBlockForLine(sourceLine, getCachedLine)
            : null;
        const editablePreviewBlockKey = editablePreviewBlock
            ? `${editablePreviewBlock.kind}:${editablePreviewBlock.startLine}:${editablePreviewBlock.endLine}`
            : '';
        const csvModeKey = csvTableMode.isEnabled ? `${csvTableMode.tableVersion || 0}:${csvTableMode.columnCount || 0}:${csvTableMode.selectedLine || 0}:${csvTableMode.selectedColumn || 0}:${csvTableMode.virtualLineCount || 0}:${csvTableMode.jsonNavigationKey}` : '0';
        const horizontalRenderKey = csvTableMode.isEnabled ? scrollContainer.scrollLeft : 0;
        const virtualHeightRenderKey = renderFullDocument ? 'full-document' : totalVirtualHeight();
        // Full-document caret moves already patch editing-row in place. Including
        // focus here rebuilds every row on the first scroll after the host focuses
        // the editor, even though neither the text nor the rendered range changed.
        const inlineMathInSourceBlock = hasInlineMathInBlock(editablePreviewBlock);
        const hasInlineMathSource = inlineMathInSourceBlock ||
            (sourceLine > 0 && !editablePreviewBlock && containsInlineMath(getCachedLine(sourceLine)));
        const hasMathDecoration = !!viewport.querySelector('.md-preview-math-decoration');
        const stablePreviewLayout = editInPreview && !hasInlineMathSource && !hasMathDecoration && (!editablePreviewBlock || ['list', 'table', 'paragraph'].includes(editablePreviewBlock.kind) ||
            (editablePreviewBlock.kind === 'code' && !isRenderedCodeFence(editablePreviewBlock.language)));
        const focusRenderKey = renderFullDocument || stablePreviewLayout ? '' : `${activeLine || 0}:${state.editingLine || 0}`;
        const searchRenderKey = JSON.stringify([searchController.query, searchController.documentVersion, searchController.matches.length,
            searchController.activeMatch?.lineNumber, searchController.activeMatch?.indexOfMatch, searchController.activeMatch?.matchLength]);
        const rangeKey = `${renderStart}:${renderEnd}:${livePreviewLayoutStart}:${livePreviewLayoutEnd}:${state.lineCount}:${scrollContainer.clientWidth}:${horizontalRenderKey}:${state.wordWrap}:${virtualHeightRenderKey}:${state.cacheVersion}:${state.inlineLivePreviewEnabled}:${editInPreview}:${focusRenderKey}:${stablePreviewLayout ? 0 : sourceLine}:${stablePreviewLayout ? '' : editablePreviewBlockKey}:${csvModeKey}:${foldingController.version}:${searchRenderKey}`;
        if (preservePointerPaint) {
            // Account for completed measurements without rebuilding unchanged
            // visible nodes, during the drag or on its following focus frame.
            // The selection shading still has to follow the pointer while the
            // rows stay untouched, otherwise a live preview drag only shows the
            // highlight once the pointer is released.
            viewportController.acceptRangeKey(rangeKey);
            if (!preserveComposition) drawEditableSelectionOverlays();
            return;
        }
        if (!csvTableMode.isEnabled || !isJsonCsvTableMode()) {
            requestMissingLines(renderStart, renderEnd);
            trimHexCacheToRange(renderStart, renderEnd);
        }
        requestFoldingLines();
        if (!viewportController.acceptRangeKey(rangeKey)) return;

        if (imeController.columnComposition) {
            return;
        }

        const composingRow = preserveComposition
            ? viewport.querySelector(`.line-text[data-line="${imeController.compositionLine}"]`)?.closest('.line-row')
            : null;
        if (preserveComposition && !composingRow) return;
        const previousViewportTop = Number(/translateY\(([-\d.]+)/.exec(viewport.style.transform)?.[1] || 0);
        const offsetY = viewportTopForLine(renderStart);
        viewport.style.transform = renderFullDocument ? 'none' : `translateY(${offsetY}px)`;

        if (csvTableMode.isEnabled) {
            const activeCell = document.activeElement?.closest?.('.csv-cell');
            const isEditingFormula = document.activeElement === csvFormulaInput;
            const isEditingActiveCell = csvTableMode.editMode === 'edit' && ((activeCell &&
                activeCell.getAttribute('contenteditable') === 'true' &&
                Number(activeCell.dataset.line || 0) === csvTableMode.selectedLine &&
                Number(activeCell.dataset.csvColumn || 0) === csvTableMode.selectedColumn) || isEditingFormula);

            if (isEditingActiveCell || csvTableMode.cellComposing) {
                return;
            }

            viewport.innerHTML = renderCsvTableRows(renderStart, renderEnd, hoveredLineNumber).join('');
            viewportController.setRenderedRange(renderStart, renderEnd);
            refreshHoveredLineFromLastPointer();
            restoreCsvFocusAfterRender();
            syncHorizontalOverflow();
            return;
        }

        const rows = [];
        const previewRows = [];
        let viewportLayoutStart = state.inlineLivePreviewEnabled ? livePreviewLayoutStart : renderStart;
        let livePreviewContextAnchorRow = '';
        const livePreviewSkipRef = { val: 0 };
        let groupedPreviewEnd = 0;
        let detectedTable = null;
        for (let line = renderStart; line <= renderEnd; line++) {
            if ((editInPreview || editTables) && line <= groupedPreviewEnd) {
                if (livePreviewContextAnchorRow) {
                    rows.push(livePreviewContextAnchorRow);
                    livePreviewContextAnchorRow = '';
                }
                line = groupedPreviewEnd;
                continue;
            }
            const hiddenFold = foldingController.containing(line);
            if (hiddenFold) {
                line = hiddenFold.end;
                continue;
            }

            const hasLine = state.cache.has(line);
            const text = hasLine ? state.cache.get(line) : '';
            const isLong = hasLine && text.length > MAX_RENDER_CHARS;
            const shouldSkipSyntaxHighlighting = isLong ||
                (hasLine && shouldSkipLineSyntaxHighlighting(text));
            const isTruncatedLongLine = isLong;
            const displayText = isTruncatedLongLine
                ? text.slice(0, MAX_RENDER_CHARS)
                : text;
            const longLineMessage = isTruncatedLongLine
                ? String(state.longLineProtectionFormat || '... too long ({0} characters)')
                    .replace('{0}', text.length.toLocaleString())
                : '';
            // A truncated contenteditable would commit only the visible prefix and destroy the
            // hidden tail. Keep the model intact and expose this row as a protected preview.
            const contentEditable = !state.readOnly && hasLine && !isTruncatedLongLine ? 'true' : 'false';
            const selectionBounds = selectionBoundsForLine(line, displayText.length);
            const isInSelection = !!selectionBounds;
            const isSelectedEmptyLine = isInSelection && displayText.length === 0 && hasCustomSelection();
            let textClass = `line-text${hasLine ? '' : ' loading'}${isLong ? ' long-line' : ''}${isTruncatedLongLine ? ' truncated-long-line' : ''}`;
            const longLineAttributes = isTruncatedLongLine
                ? ` data-long-line-message="${escapeHtml(longLineMessage)}" title="${escapeHtml(longLineMessage)}"`
                : '';
            const shouldShowSelectionSource = state.inlineLivePreviewEnabled &&
                hasLine &&
                !isLong &&
                !!selectionBounds &&
                (selectionController.isSelecting || hasCustomSelection());
            const isEditablePreviewBlockLine = !!editablePreviewBlock &&
                line >= editablePreviewBlock.startLine &&
                line <= editablePreviewBlock.endLine;
            const tableCandidate = editTables && hasLine && !isLong && /^\s*\\?\|/.test(text);
            let detectedPreviewBlock = isEditablePreviewBlockLine ? editablePreviewBlock : null;
            if (editInPreview || tableCandidate) {
                detectedPreviewBlock = detectedTable && line <= detectedTable.endLine
                    ? detectedTable
                    : findEditablePreviewBlockContaining(line, state.lineCount, getCachedLine, previewBlockOptions);
                if (detectedPreviewBlock?.kind === 'table') detectedTable = detectedPreviewBlock;
            }
            const editTable = tableCandidate && detectedPreviewBlock?.kind === 'table';
            const blockHasInlineMath = hasInlineMathInBlock(detectedPreviewBlock);
            const mathTable = detectedPreviewBlock?.kind === 'table' && blockHasInlineMath;
            const standaloneMath = !detectedPreviewBlock && containsInlineMath(text);
            const isRenderedBlockLine = detectedPreviewBlock?.kind === 'math' ||
                (detectedPreviewBlock?.kind === 'code' && isRenderedCodeFence(detectedPreviewBlock.language)) ||
                blockHasInlineMath || standaloneMath;
            const renderedSourceBlock = isEditablePreviewBlockLine &&
                (inlineMathInSourceBlock || editablePreviewBlock.kind === 'math' || (editablePreviewBlock.kind === 'code' &&
                    isRenderedCodeFence(editablePreviewBlock.language)))
                ? editablePreviewBlock : standaloneMath && line === sourceLine ? { startLine: line, endLine: line } : null;
            const isRenderedSourceLine = !!renderedSourceBlock;
            const shouldShowSource = line === sourceLine ||
                !!foldingController.collapsedRange(line) ||
                isEditablePreviewBlockLine ||
                shouldShowSelectionSource ||
                isLong ||
                !state.inlineLivePreviewEnabled ||
                (imeController.isComposing && !preserveComposition) ||
                !hasLine;
            const isInlineLivePreviewSourceLine = state.inlineLivePreviewEnabled &&
                hasLine &&
                shouldShowSource &&
                !isLong &&
                (!imeController.isComposing || preserveComposition);
            // Long JSON rows skip token spans independently of search and selection overlays.
            let lineContent = renderLineContent(
                line,
                displayText,
                shouldSkipSyntaxHighlighting || isRenderedSourceLine || mathTable,
                isInlineLivePreviewSourceLine);
            let livePreviewClass = '';
            let liveContentEditable = contentEditable;
            let livePreviewAttributes = '';
            let previewDecoration = '';
            let editableLineNumber = line;
            let renderedLivePreviewLine = null;
            if (isEditablePreviewBlockLine) {
                const blockEdgeClass = `${line === editablePreviewBlock.startLine ? ' live-preview-source-block-start' : ''}${line === editablePreviewBlock.endLine ? ' live-preview-source-block-end' : ''}`;
                const isMathFenceLine = editablePreviewBlock.kind === 'math' &&
                    (line < editablePreviewBlock.bodyStartLine || line > editablePreviewBlock.bodyEndLine);
                const blockMetaClass = editablePreviewBlock.kind === 'code'
                    ? `${line < editablePreviewBlock.bodyStartLine || line > editablePreviewBlock.bodyEndLine ? ' live-preview-source-code-fence' : ''}`
                    : editablePreviewBlock.kind === 'math'
                        ? `${isMathFenceLine ? ' live-preview-source-math-fence' : ''}`
                        : `${editablePreviewBlock.kind === 'table' && line === editablePreviewBlock.separatorLine ? ' live-preview-source-table-separator' : ''}`;
                livePreviewClass = ` live-preview-source-block live-preview-source-${editablePreviewBlock.kind}${blockEdgeClass}${blockMetaClass}`;
                if (inlineMathInSourceBlock) livePreviewClass += ' live-preview-source-math';
                const commonAttributes = ` data-live-preview-block-kind="${editablePreviewBlock.kind}" data-live-preview-block-start="${editablePreviewBlock.startLine}" data-live-preview-block-end="${editablePreviewBlock.endLine}"`;
                livePreviewAttributes = editablePreviewBlock.kind === 'code'
                    ? `${commonAttributes} data-live-preview-block-body-start="${editablePreviewBlock.bodyStartLine}" data-live-preview-block-body-end="${editablePreviewBlock.bodyEndLine}" data-live-preview-block-language="${escapeHtml(editablePreviewBlock.language || '')}"`
                    : editablePreviewBlock.kind === 'math'
                        ? `${commonAttributes} data-live-preview-block-body-start="${editablePreviewBlock.bodyStartLine}" data-live-preview-block-body-end="${editablePreviewBlock.bodyEndLine}" data-live-preview-block-opener="${escapeHtml(editablePreviewBlock.opener || '')}"`
                    : editablePreviewBlock.kind === 'table'
                        ? `${commonAttributes} data-live-preview-block-separator="${editablePreviewBlock.separatorLine}"`
                        : commonAttributes;
                if (isMathFenceLine) {
                    liveContentEditable = 'false';
                }
            } else if (isInlineLivePreviewSourceLine) {
                livePreviewClass = ' live-preview-source-line';
                if (standaloneMath) livePreviewClass += ' live-preview-source-block live-preview-source-math live-preview-source-block-end';
            }
            const livePreviewOptions = {
                ...previewBlockOptions,
                mode: 'markdown',
                interactiveTaskLists: !state.readOnly,
                renderCharts: true,
                baseHref: state.livePreviewBaseHref || '',
                localResourceVersion: state.livePreviewLocalResourceVersion || '0',
                failedImageSources: livePreviewFailedImages,
                tabSize: state.tabSize || 4,
                rangeEnd: renderEnd,
                requireClosedFence: true,
                sourceLine: sourceLine
            };

            if (editInPreview && isInlineLivePreviewSourceLine && !isRenderedSourceLine) {
                livePreviewClass += ' live-preview-row markdown-preview-edit-row';
            }

            // Put the rendered result after every source line, including the
            // closing fence, so a tall diagram cannot overlap its own editor.
            if (isRenderedSourceLine && (editInPreview || hasInlineMathSource) && line === renderedSourceBlock.endLine) {
                const preview = renderPreviewLineAt(renderedSourceBlock.startLine, state.lineCount, getCachedLine,
                    { ...livePreviewOptions, sourceLine: 0 }, { val: 0 });
                if (!preview.pending && !preview.source) {
                    const language = renderedSourceBlock.language?.toLowerCase();
                    const previewClass = isChartFence(language) ? 'md-preview-chart-decoration'
                        : language === 'mermaid' ? 'md-preview-mermaid-decoration'
                        : language === 'svg' ? 'md-preview-svg-decoration' : 'md-preview-math-decoration';
                    previewDecoration = `<div class="md-preview-block-decoration ${previewClass}" contenteditable="false" aria-hidden="true">${preview.html}</div>`;
                }
            }

            if (state.inlineLivePreviewEnabled && hasLine && shouldShowSource && !isLong && (!imeController.isComposing || preserveComposition)) {
                if (!isEditablePreviewBlockLine && line !== sourceLine && !foldingController.collapsedRange(line)) {
                    renderedLivePreviewLine = renderPreviewLineAt(
                        line,
                        state.lineCount,
                        getCachedLine,
                        livePreviewOptions,
                        livePreviewSkipRef);
                    if (renderedLivePreviewLine.extendRangeEnd > renderEnd) {
                        const nextEnd = Math.min(state.lineCount, renderedLivePreviewLine.extendRangeEnd);
                        requestMissingLines(renderEnd + 1, nextEnd);
                        renderEnd = nextEnd;
                    }
                }
            } else if (state.inlineLivePreviewEnabled && hasLine && !shouldShowSource) {
                renderedLivePreviewLine = renderPreviewLineAt(
                    line,
                    state.lineCount,
                    getCachedLine,
                    livePreviewOptions,
                    livePreviewSkipRef);
                if (renderedLivePreviewLine.extendRangeEnd > renderEnd) {
                    const nextEnd = Math.min(state.lineCount, renderedLivePreviewLine.extendRangeEnd);
                    requestMissingLines(renderEnd + 1, nextEnd);
                    renderEnd = nextEnd;
                }
                if (!renderedLivePreviewLine.pending && !renderedLivePreviewLine.source) {
                    lineContent = wrapPreviewHtmlSearchMatches(
                        renderedLivePreviewLine.html,
                        line,
                        renderedLivePreviewLine.endLine || line);
                    liveContentEditable = 'false';
                    livePreviewClass = renderedLivePreviewLine.skipped
                        ? ' live-preview-skipped'
                        : renderedLivePreviewLine.empty
                            ? ' live-preview-row live-preview-empty'
                            : ' live-preview-row';
                }
            }
            if ((editInPreview || editTable) && !isRenderedBlockLine && hasLine && !isLong && !foldingController.collapsedRange(line)) {
                const grouped = renderGroupedEditableMarkdown(line, state, livePreviewOptions, groupedPreviewEnd);
                const ownsMultilineHtml = !grouped.pending && !grouped.source && grouped.endLine > line &&
                    !['code', 'math'].includes(findEditablePreviewBlockContaining(line, state.lineCount, getCachedLine, livePreviewOptions)?.kind);
                if (grouped.empty || grouped.skipped || ownsMultilineHtml || /<(?:span|tr) class="line-text md-preview-embedded-line(?: |")/.test(grouped.html || '')) {
                    renderedLivePreviewLine = grouped;
                    groupedPreviewEnd = Math.max(groupedPreviewEnd, grouped.endLine || line);
                    if (grouped.extendRangeEnd > renderEnd) {
                        requestMissingLines(renderEnd + 1, grouped.extendRangeEnd);
                        renderEnd = Math.min(state.lineCount, grouped.extendRangeEnd);
                    }
                    lineContent = grouped.html || '';
                    liveContentEditable = 'false';
                    livePreviewClass = grouped.skipped ? ' live-preview-skipped' : ' live-preview-row markdown-preview-group-row';
                    textClass = 'md-preview-block';
                    livePreviewAttributes = '';
                    previewDecoration = '';
                    if (grouped.empty) {
                        const emptyFocusLine = state.editingLine || sourceLine || state.currentLine;
                        editableLineNumber = emptyFocusLine >= line && emptyFocusLine <= groupedPreviewEnd ? emptyFocusLine : line;
                        lineContent = renderEditableMarkdownLine(state.cache.get(editableLineNumber) || '', editableLineNumber, state, previewBlockOptions);
                        liveContentEditable = state.readOnly ? 'false' : 'true';
                        livePreviewClass = ' live-preview-row live-preview-empty markdown-preview-edit-row';
                        textClass = 'line-text';
                    }
                } else if (!grouped.pending && !grouped.source && grouped.endLine === line &&
                    !['code', 'math'].includes(findEditablePreviewBlockContaining(line, state.lineCount, getCachedLine, livePreviewOptions)?.kind)) {
                    lineContent = renderEditableMarkdownLine(text, line, state, previewBlockOptions);
                    liveContentEditable = contentEditable;
                    livePreviewClass = ' live-preview-row markdown-preview-edit-row';
                    livePreviewAttributes = '';
                    previewDecoration = '';
                }
            }
            if ((editInPreview || editTable) && !mathTable) {
                lineContent = wrapPreviewHtmlSearchMatches(lineContent, line,
                    renderedLivePreviewLine?.endLine || line, true);
            }
            const dirtyType = !state.showDirtyLines || state.language === 'hex'
                ? null
                : state.dirtyLines.get(line);
            const dirtyClass = dirtyType ? ` dirty-${dirtyType}` : '';
            const editingClass = line === activeLine || line === state.editingLine || line === imeController.compositionLine
                ? ' editing-row'
                : '';
            const hoveredClass = line === hoveredLineNumber ? ' hovered-row' : '';
            const foldRange = foldingController.ranges.get(line);
            const collapsedFold = foldingController.collapsedRange(line);
            const foldLabel = collapsedFold ? state.foldExpandText : state.foldCollapseText;
            const foldToggle = foldRange
                ? `<button type="button" class="fold-toggle" data-line="${line}" aria-expanded="${!collapsedFold}" aria-label="${escapeHtml(foldLabel || '')}" title="${escapeHtml(foldLabel || '')}">${collapsedFold ? '▸' : '▾'}</button>`
                : '';
            const foldSummaryLabel = collapsedFold
                ? String(state.foldSelectionFormat || '').replace('{0}', collapsedFold.end - line)
                : '';
            const foldSummary = collapsedFold
                ? `<button type="button" class="fold-summary" data-line="${line}" aria-label="${escapeHtml(foldSummaryLabel)}" title="${escapeHtml(foldSummaryLabel)}">⋯ ${collapsedFold.end - line}</button>`
                : '';
            const rowHtml =
                `<div class="line-row${collapsedFold ? ' folded-row' : ''}${livePreviewClass}${editingClass}${hoveredClass}${isInSelection ? ' selected-row' : ''}${isSelectedEmptyLine ? ' selected-empty-row' : ''}${dirtyClass}" data-line="${line}" data-preview-end-line="${renderedLivePreviewLine?.endLine || line}"${livePreviewAttributes}>` +
                `<div class="line-number">${foldToggle}${line}</div>` +
                `<div class="${textClass}" contenteditable="${liveContentEditable}" spellcheck="false" data-line="${editableLineNumber}"${longLineAttributes}>${lineContent}</div>` +
                foldSummary +
                previewDecoration +
                `</div>`;
            if (state.inlineLivePreviewEnabled) {
                previewRows.push({ line, html: rowHtml, pending: !hasLine || !!renderedLivePreviewLine?.pending });
            }

            if (state.inlineLivePreviewEnabled && line < livePreviewLayoutStart) {
                if (renderedLivePreviewLine &&
                    !renderedLivePreviewLine.pending &&
                    !renderedLivePreviewLine.source &&
                    !renderedLivePreviewLine.skipped &&
                    Number(renderedLivePreviewLine.endLine || line) >= livePreviewLayoutStart) {
                    viewportLayoutStart = line;
                    livePreviewContextAnchorRow = rowHtml;
                }
                continue;
            }

            if (state.inlineLivePreviewEnabled && line > livePreviewLayoutEnd) {
                continue;
            }

            if (livePreviewContextAnchorRow) {
                rows.push(livePreviewContextAnchorRow);
                livePreviewContextAnchorRow = '';
            }
            rows.push(rowHtml);
        }

        if (livePreviewContextAnchorRow) rows.push(livePreviewContextAnchorRow);
        viewport.style.transform = renderFullDocument
            ? 'none'
            : `translateY(${viewportTopForLine(viewportLayoutStart)}px)`;
        if (preserveComposition && composingRow) {
            const template = document.createElement('template');
            template.innerHTML = rows.join('');
            const nextRows = [...template.content.children];
            const currentRows = [...viewport.children];
            const startOf = row => Number(row.dataset.line);
            const endOf = row => Number(row.dataset.previewEndLine || row.dataset.line);
            let preservedStart = startOf(composingRow);
            let preservedEnd = endOf(composingRow);
            const overlaps = row => startOf(row) <= preservedEnd && endOf(row) >= preservedStart;
            // A committed syllable can merge/split its former blank row before
            // the next syllable's composition starts. Keep all old rows covered
            // by that regrouping, rather than painting another copy of them.
            let expanded;
            do {
                expanded = false;
                for (const row of [...currentRows, ...nextRows]) {
                    if (!overlaps(row)) continue;
                    const start = Math.min(preservedStart, startOf(row));
                    const end = Math.max(preservedEnd, endOf(row));
                    expanded ||= start !== preservedStart || end !== preservedEnd;
                    preservedStart = start;
                    preservedEnd = end;
                }
            } while (expanded);
            const preservedRows = currentRows.filter(overlaps);
            const preservedTops = new Map(preservedRows.map(row => [row,
                Number(row.dataset.compositionDocumentTop ?? (previousViewportTop + row.offsetTop))]));
            const isInRenderWindow = nextRows.some(overlaps);
            // Keep the composing rows in place and reuse unchanged surrounding
            // blocks too. Recreating images/math on each syllable changes their
            // measured heights and moves the viewport even in mid-document.
            for (const row of preservedRows) {
                if (isInRenderWindow) {
                    row.style.removeProperty('position');
                    row.style.removeProperty('top');
                    delete row.dataset.compositionDocumentTop;
                } else {
                    const top = preservedTops.get(row);
                    row.dataset.compositionDocumentTop = String(top);
                    row.style.position = 'absolute';
                    row.style.top = `${top - viewportTopForLine(viewportLayoutStart)}px`;
                }
            }
            const markupByLine = new Map(previewRows.map(row => [row.line, row]));
            const paintRows = nextRows.filter(row => !overlaps(row)).map(row => markupByLine.get(startOf(row)));
            const protectedRows = preservedRows.map(row => ({ line: startOf(row), pending: true }));
            const desiredRows = isInRenderWindow
                ? [...paintRows, ...protectedRows].sort((a, b) => a.line - b.line)
                : [...protectedRows, ...paintRows];
            patchLivePreviewRows(viewport, desiredRows, livePreviewRowMarkup, new Set(preservedRows));
        } else if (state.inlineLivePreviewEnabled) {
            const visibleRows = new Set(rows);
            patchLivePreviewRows(viewport, previewRows.filter(row => visibleRows.has(row.html)), livePreviewRowMarkup);
        } else {
            viewport.innerHTML = rows.join('');
        }
        viewportController.setRenderedRange(renderStart, renderEnd);
        syncHorizontalOverflow();

        refreshHoveredLineFromLastPointer();

        if (!preserveComposition) watchLivePreviewImages();
        if (renderFullDocument) {
            setupVirtualHeight();
        } else {
            measureRenderedRows(true);
        }
        if (!preserveComposition) {
            void renderPreviewEmbeds(viewport, () => measureRenderedRows(true, true), {
                errorLabel: state.chartErrorLabel,
                shouldDefer: () => imeController.isComposing
            });
        }

        if (!preserveComposition && pendingInlineLivePreviewFocus) {
            focusPendingInlineLivePreviewLine();
        } else if (!preserveComposition && isFocused && activeLine !== null) {
            const targetLine = selectionController.selection?.isFullDocument ? activeLine : state.currentLine;
            const targetCaret = targetLine === activeLine ? activeCaret : Math.max(0, state.currentColumn - 1);
            const element = viewport.querySelector(`.line-text[data-line="${targetLine}"]`);
            if (element && element.getAttribute('contenteditable') === 'true') {
                setCaret(element, targetCaret, 0, true, !(state.foldScrollRestore || state.editScrollRestore));
            }
        }

        syncMarkdownListLineNumbers();
        if (!preserveComposition) drawEditableSelectionOverlays();
        syncMarkdownTableUi();
        if (state.foldScrollRestore) {
            scrollContainer.scrollTop = state.foldScrollRestore.top;
            scrollContainer.scrollLeft = state.foldScrollRestore.left;
            state.foldScrollRestore = null;
        }
        if (state.editScrollRestore) {
            scrollContainer.scrollTop = state.editScrollRestore.top;
            scrollContainer.scrollLeft = state.editScrollRestore.left;
            state.editScrollRestore = null;
        }
        revealPendingInputCaret();
        if (editInPreview) lastPreviewPaint = { scrollTop: scrollContainer.scrollTop,
            scrollLeft: scrollContainer.scrollLeft, width: scrollContainer.clientWidth,
            height: scrollContainer.clientHeight, revision: state.cache.revision };
    }

    function focusLineWithRetry(lineNumber, columnZeroBased, retries = 20, focusToken = 0) {
        const schedule = retries === 20 ? requestAnimationFrame : callback => setTimeout(callback, 35);
        schedule(() => {
            if (focusToken && pendingInlineLivePreviewFocus?.token !== focusToken) {
                return;
            }
            const element = viewport.querySelector(`.line-text[data-line="${lineNumber}"]`);
            if (element && element.getAttribute('contenteditable') === 'true') {
                const pendingFocus = pendingInlineLivePreviewFocus;
                setCaret(element, columnZeroBased);
                restoreInlineLivePreviewScroll(pendingFocus);
                if (!focusToken || pendingInlineLivePreviewFocus?.token === focusToken) {
                    pendingInlineLivePreviewFocus = null;
                }
                scheduleInlineLivePreviewScrollRestore(pendingFocus);
            } else if (retries > 0) {
                focusLineWithRetry(lineNumber, columnZeroBased, retries - 1, focusToken);
            }
        });
    }

    function restoreInlineLivePreviewScroll(focus) {
        if (!focus?.preserveScroll || focus.scrollToken !== inlineLivePreviewScrollSeq) return;

        preserveScrollTop(focus.scrollTop);
        const maxScrollTop = Math.max(0, scrollContainer.scrollHeight - scrollContainer.clientHeight);
        scrollContainer.scrollTop = Math.min(maxScrollTop, Math.max(0, Number(focus.scrollTop || 0)));
        scrollContainer.scrollLeft = Math.max(0, Number(focus.scrollLeft || 0));
    }

    function scheduleInlineLivePreviewScrollRestore(focus) {
        if (!focus?.preserveScroll) return;

        restoreInlineLivePreviewScroll(focus);
        requestAnimationFrame(() => {
            restoreInlineLivePreviewScroll(focus);
            requestAnimationFrame(() => restoreInlineLivePreviewScroll(focus));
        });
        setTimeout(() => restoreInlineLivePreviewScroll(focus), 80);
    }

    function containsInlineLivePreviewBlockLine(block, lineNumber) {
        return !!block &&
            lineNumber >= block.startLine &&
            lineNumber <= block.endLine;
    }

    function isInlinePreviewBlockInside(outerBlock, innerBlock) {
        return !!outerBlock && !!innerBlock &&
            innerBlock.startLine >= outerBlock.startLine &&
            innerBlock.endLine <= outerBlock.endLine;
    }

    function editablePreviewBlockForLine(lineNumber, getLine) {
        if (!state.inlineLivePreviewEnabled || !lineNumber) {
            state.inlineLivePreviewEditableBlock = null;
            return null;
        }

        const existing = state.inlineLivePreviewEditableBlock;
        const detected = findEditablePreviewBlockContaining(lineNumber, state.lineCount, getLine, {
            tabSize: state.tabSize || 4,
            outermostList: true
        });
        if (containsInlineLivePreviewBlockLine(existing, lineNumber) &&
            (!detected || isInlinePreviewBlockInside(existing, detected))) {
            return existing;
        }

        if (detected) {
            state.inlineLivePreviewEditableBlock = detected;
            return detected;
        }

        if (containsInlineLivePreviewBlockLine(existing, lineNumber)) {
            return existing;
        }

        state.inlineLivePreviewEditableBlock = null;
        return null;
    }

    function editablePreviewBlockFromRow(row) {
        if (!row?.classList?.contains('live-preview-source-block')) return null;
        const startLine = Number(row.dataset.livePreviewBlockStart || 0);
        const endLine = Number(row.dataset.livePreviewBlockEnd || 0);
        const kind = row.dataset.livePreviewBlockKind || '';
        if (!kind || !startLine || !endLine) return null;

        const block = { kind, startLine, endLine };
        if (kind === 'code') {
            block.bodyStartLine = Number(row.dataset.livePreviewBlockBodyStart || startLine + 1);
            block.bodyEndLine = Number(row.dataset.livePreviewBlockBodyEnd || endLine - 1);
            block.language = row.dataset.livePreviewBlockLanguage || '';
        } else if (kind === 'math') {
            block.bodyStartLine = Number(row.dataset.livePreviewBlockBodyStart || startLine + 1);
            block.bodyEndLine = Number(row.dataset.livePreviewBlockBodyEnd || endLine - 1);
            block.opener = row.dataset.livePreviewBlockOpener || '';
        } else if (kind === 'table') {
            block.separatorLine = Number(row.dataset.livePreviewBlockSeparator || startLine + 1);
        }
        return block;
    }

    function keepEditablePreviewBlockFromElement(element) {
        if (!state.inlineLivePreviewEnabled || !element) return;
        const block = editablePreviewBlockFromRow(element.closest('.line-row'));
        if (block) {
            state.inlineLivePreviewEditableBlock = block;
        }
    }

    function editableLineForMathBlock(lineNumber, block) {
        const bodyStartLine = Math.min(
            block.endLine,
            Math.max(block.startLine, Number(block.bodyStartLine || block.startLine + 1)));
        const bodyEndLine = Math.max(
            bodyStartLine,
            Math.min(block.endLine, Number(block.bodyEndLine || block.endLine - 1)));
        return Math.min(bodyEndLine, Math.max(bodyStartLine, Number(lineNumber || bodyStartLine)));
    }

    function beginInlineLivePreviewEdit(lineNumber, columnZeroBased = 0, options = {}) {
        let safeLine = Math.min(Math.max(1, Number(lineNumber || 1)), state.lineCount);
        const block = findEditablePreviewBlockContaining(
            safeLine,
            state.lineCount,
            line => state.cache.has(line) ? state.cache.get(line) : undefined,
            {
                tabSize: state.tabSize || 4,
                outermostList: true
            });
        if (block?.kind === 'math') {
            safeLine = editableLineForMathBlock(safeLine, block);
        }

        const text = state.cache.get(safeLine) || '';
        const safeColumn = Math.max(0, Math.min(Number(columnZeroBased || 0), text.length));
        const token = ++inlineLivePreviewFocusSeq;
        const preserveScroll = !!options.preserveScroll;
        const savedScrollTop = preserveScroll
            ? Math.max(0, Number(options.scrollTop ?? scrollContainer.scrollTop))
            : 0;
        const savedScrollLeft = preserveScroll
            ? Math.max(0, Number(options.scrollLeft ?? scrollContainer.scrollLeft))
            : 0;
        if (preserveScroll) {
            state.alignCaretToY = null;
            preserveScrollTop(savedScrollTop);
        }
        pendingInlineLivePreviewFocus = {
            line: safeLine,
            column: safeColumn,
            token,
            scrollToken: ++inlineLivePreviewScrollSeq,
            preserveScroll,
            scrollTop: savedScrollTop,
            scrollLeft: savedScrollLeft
        };
        const activeElement = document.activeElement?.closest?.('.line-text');
        if (activeElement && Number(activeElement.dataset.line || 0) !== safeLine) {
            activeElement.blur();
        }
        state.inlineLivePreviewSourceLine = safeLine;
        state.inlineLivePreviewEditableBlock = block;
        state.editingLine = safeLine;
        state.currentLine = safeLine;
        state.currentColumn = safeColumn + 1;
        queueRender(true);
        scheduleInlineLivePreviewScrollRestore(pendingInlineLivePreviewFocus);
        focusLineWithRetry(safeLine, safeColumn, 20, token);

        setTimeout(() => {
            if (pendingInlineLivePreviewFocus?.token !== token) return;
            pendingInlineLivePreviewFocus = null;
            if (!document.activeElement?.closest?.(`.line-text[data-line="${safeLine}"]`)) {
                viewportController.invalidateRenderRange();
                queueRender(true);
            }
        }, 1600);
    }

    function focusPendingInlineLivePreviewLine() {
        const pending = pendingInlineLivePreviewFocus;
        if (!pending) return;
        const element = viewport.querySelector(`.line-text[data-line="${pending.line}"]`);
        if (element && element.getAttribute('contenteditable') === 'true') {
            setCaret(element, pending.column);
            restoreInlineLivePreviewScroll(pending);
            if (pendingInlineLivePreviewFocus?.token === pending.token) {
                pendingInlineLivePreviewFocus = null;
            }
            scheduleInlineLivePreviewScrollRestore(pending);
            return;
        }
        focusLineWithRetry(pending.line, pending.column, 20, pending.token);
    }

    function clearPendingInlineLivePreviewFocus() {
        pendingInlineLivePreviewFocus = null;
    }

    function clearPendingInlineLivePreviewFocusForLine(lineNumber) {
        if (pendingInlineLivePreviewFocus?.line === lineNumber) {
            pendingInlineLivePreviewFocus = null;
        }
    }

    function pendingInlineLivePreviewLine() {
        return pendingInlineLivePreviewFocus?.line || 0;
    }

    function watchLivePreviewImages() {
        if (!state.inlineLivePreviewEnabled) return;
        viewport.querySelectorAll('.live-preview-row img, .md-preview-svg-decoration img').forEach(img => {
            if (img.dataset.livePreviewImageWatch === '1') return;
            img.dataset.livePreviewImageWatch = '1';
            const src = img.getAttribute('src');
            if (!src) return;
            const imageKey = img.dataset.previewImageKey || src;
            if (livePreviewProcessedImages.has(imageKey)) return;

            let settled = false;
            const finish = loaded => {
                if (settled) return;
                settled = true;
                livePreviewProcessedImages.add(imageKey);
                if (!loaded) {
                    livePreviewFailedImages.add(imageKey);
                    if (img.closest('.markdown-preview-edit-row .line-text, .md-preview-embedded-line')) {
                        // The alt text already belongs to the hidden Markdown
                        // source. Adding another text node would corrupt saves.
                        img.remove();
                    } else {
                        img.replaceWith(document.createTextNode(img.getAttribute('alt') || ''));
                    }
                }
                viewportController.invalidateRenderRange();
                measureRenderedRows(true, true);
            };
            if (img.complete) {
                finish(img.naturalWidth > 0);
            } else {
                img.addEventListener('load', () => finish(true), { once: true });
                img.addEventListener('error', () => finish(false), { once: true });
            }
        });
    }

    return {
        beginInlineLivePreviewEdit,
        clearPendingInlineLivePreviewFocus,
        clearPendingInlineLivePreviewFocusForLine,
        focusLineWithRetry,
        keepEditablePreviewBlockFromElement,
        lineNumberFromPointerCoordinates,
        pendingInlineLivePreviewLine,
        render,
        setHoveredLineNumber,
        updateHoveredLineFromCoordinates,
        updateHoveredLineFromPointer
    };
}

export { createEditorRenderer };
