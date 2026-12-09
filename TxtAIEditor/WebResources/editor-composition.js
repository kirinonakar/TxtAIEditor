import { ImePhase } from './editor-ime-state.js';
import { updateGroupedMarkdownElement, usesMarkdownPreviewEditing } from './editor-markdown-preview-edit.js';

export function createEditorCompositionHandlers({
    activeColumnSelection,
    activeEditableElement,
    caretRectForOffset,
    cleanDirtyMarker,
    clearCustomSelectionVisuals,
    cloneEditorSelection,
    compositionSelectionRange,
    drawEditableSelectionOverlays,
    focusLine,
    getCaretOffset,
    imeController,
    lineTextFromElement,
    makeEditablePlainText,
    markDirty,
    measureRenderedRows,
    normalizeSelection,
    post,
    queueRender,
    renderLineContent,
    replaceColumnSelectionWith,
    reportCursorAndSelection,
    scrollContainer,
    selectionController,
    setCaret,
    setNativeSelectionRangeInElement,
    setupVirtualHeight,
    shiftCachedLines,
    state,
    syncCustomSelectionClass,
    viewportController,
    viewport
}) {
function beginPendingImeSelectionCollapse(element, line, column) {
    imeController.pendingSelectionCollapse = {
        element,
        line,
        column,
        time: performance.now()
    };
}

function clearPendingImeSelectionCollapse() {
    imeController.pendingSelectionCollapse = null;
}

function isPendingImeSelectionCollapseFor(element, event = null) {
    const pending = imeController.pendingSelectionCollapse;
    if (!pending || pending.element !== element) return false;
    if (performance.now() - pending.time > 500) {
        imeController.pendingSelectionCollapse = null;
        return false;
    }
    return true;
}

function createRangeCompositionEditCommand(selection) {
    const originalSelection = cloneEditorSelection(selection);
    const { start, end } = originalSelection;
    const prefix = (state.cache.get(start.line) ?? '').slice(0, start.column);
    const suffix = (state.cache.get(end.line) ?? '').slice(end.column);
    const collapsedText = prefix + suffix;

    return {
        type: 'replaceRange',
        selection: originalSelection,
        start,
        end,
        collapsedText,
        caretColumn: Math.max(0, Math.min(start.column, collapsedText.length)),
        removedLineCount: Math.max(0, end.line - start.line)
    };
}

function applyLocalRangeCompositionEdit(command, preferredElement = null) {
    if (!command || command.type !== 'replaceRange') return null;

    const { start, end, collapsedText, caretColumn, removedLineCount } = command;
    selectionController.selection = null;
    selectionController.anchor = { line: start.line, column: caretColumn };
    state.currentLine = start.line;
    state.currentColumn = caretColumn + 1;
    state.editingLine = start.line;
    syncCustomSelectionClass();
    clearCustomSelectionVisuals();

    state.cache.set(start.line, collapsedText);
    for (let line = start.line + 1; line <= end.line; line++) {
        state.cache.delete(line);
    }
    if (removedLineCount > 0) {
        shiftCachedLines(end.line + 1, -removedLineCount);
        state.lineCount = Math.max(1, state.lineCount - removedLineCount);
        setupVirtualHeight();
    }
    state.cacheVersion++;

    if (!cleanDirtyMarker(start.line)) {
        markDirty(start.line, 'mod');
    }

    const incomingLine = Number(preferredElement?.dataset?.line || 0);
    const incomingElementIsInsideSelection = preferredElement &&
        preferredElement.getAttribute?.('contenteditable') === 'true' &&
        incomingLine >= start.line && incomingLine <= end.line;
    const startRow = viewport.querySelector(`.line-row[data-line="${start.line}"]`);
    const startTextElement = startRow?.querySelector('.line-text') || null;
    let targetElement = incomingElementIsInsideSelection ? preferredElement : startTextElement;

    if (targetElement?.getAttribute?.('contenteditable') === 'true') {
        makeEditablePlainText(targetElement, null, false);
        targetElement.textContent = collapsedText;
    }

    const collapsedElement = syncRenderedRowsAfterCompositionSelectionCollapse(
        start.line,
        end.line,
        collapsedText,
        caretColumn,
        targetElement
    );

    viewportController.invalidateRenderRange();
    if (state.wordWrap) {
        measureRenderedRows(false);
    }
    return collapsedElement || targetElement || startTextElement || preferredElement;
}

function commitRangeCompositionEdit(command, insertedText) {
    if (!command || command.type !== 'replaceRange') return false;
    const { start, end } = command;
    post({
        type: 'rangeEdit',
        startLine: start.line,
        startColumn: start.column + 1,
        endLine: end.line,
        endColumn: end.column + 1,
        text: String(insertedText ?? ''),
        isCompositionCommit: true
    });
    post({ type: 'contentChanged' });
    return true;
}

function syncRenderedRowsAfterCompositionSelectionCollapse(startLine, endLine, nextText, caretColumn, preferredElement = null) {
    const removedLineCount = Math.max(0, Number(endLine || startLine) - Number(startLine || 1));
    const start = Number(startLine || 1);
    const end = Number(endLine || start);
    const preferredRow = preferredElement?.closest?.('.line-row') || null;
    const preferredLine = Number(preferredElement?.dataset?.line || preferredRow?.dataset?.line || 0);
    const rowInfos = [...viewport.querySelectorAll('.line-row')].map(row => ({
        row,
        line: Number(row.dataset.line || 0)
    }));

    let targetRow = null;
    if (preferredRow && preferredLine >= start && preferredLine <= end) {
        targetRow = preferredRow;
    } else {
        targetRow = viewport.querySelector(`.line-row[data-line="${start}"]`);
    }

    const oldTargetRect = targetRow ? targetRow.getBoundingClientRect() : null;

    // 선택의 focus 행을 DOM에서 이동시키면 WebView2가 현재 IME 키를 잃을 수 있다.
    // 형제 행만 제거하면 focus 행은 연결된 상태로 선택 시작 위치까지 자연스럽게 당겨진다.
    for (const info of rowInfos) {
        if (!info.line) continue;
        if (info.row === targetRow) continue;
        if (info.line >= start && info.line <= end) {
            info.row.remove();
        }
    }

    if (targetRow) {
        targetRow.dataset.line = String(start);
        targetRow.classList.remove('selected-row', 'selected-empty-row');
        const numberElement = targetRow.querySelector('.line-number');
        if (numberElement) numberElement.textContent = String(start);
        const textElement = targetRow.querySelector('.line-text');
        if (textElement) {
            textElement.dataset.line = String(start);
            if (textElement.childNodes.length === 1 && textElement.firstChild?.nodeType === Node.TEXT_NODE) {
                textElement.firstChild.nodeValue = String(nextText ?? '');
            } else {
                textElement.textContent = String(nextText ?? '');
            }
            const column = Math.max(0, Math.min(Number(caretColumn || 0), textElement.textContent.length));
            const textNode = textElement.firstChild;
            if (!imeController.textareaBypassActive) {
                const range = document.createRange();
                if (textNode && textNode.nodeType === Node.TEXT_NODE) {
                    range.setStart(textNode, column);
                } else {
                    range.setStart(textElement, 0);
                }
                range.collapse(true);
                const selection = window.getSelection();
                if (selection) {
                    selection.removeAllRanges();
                    selection.addRange(range);
                }
            }
        }
    }

    if (removedLineCount > 0) {
        for (const info of rowInfos) {
            if (!info.line || info.row === targetRow || !info.row.isConnected) continue;
            if (info.line > end) {
                const newLine = info.line - removedLineCount;
                info.row.dataset.line = String(newLine);
                info.row.classList.remove('selected-row', 'selected-empty-row');
                const numberElement = info.row.querySelector('.line-number');
                if (numberElement) numberElement.textContent = String(newLine);
                const textElement = info.row.querySelector('.line-text');
                if (textElement) {
                    textElement.dataset.line = String(newLine);
                    if (state.cache.has(newLine)) {
                        // This row is outside the IME host. Re-highlight it after its line number
                        // shifts instead of flattening its syntax-token spans to plain text.
                        const text = state.cache.get(newLine) || '';
                        if (!updateGroupedMarkdownElement(textElement, text, state)) textElement.innerHTML = renderLineContent(newLine, text);
                    }
                }
            }
        }
    }

    clearCustomSelectionVisuals();
    if (state.wordWrap) {
        measureRenderedRows(false);
    }

    if (targetRow && oldTargetRect) {
        const newTargetRect = targetRow.getBoundingClientRect();
        const diffY = newTargetRect.top - oldTargetRect.top;
        if (Math.abs(diffY) > 0.5) {
            scrollContainer.scrollTop = Math.max(0, scrollContainer.scrollTop + diffY);
        }
    }

    return targetRow?.querySelector?.('.line-text') || null;
}

function prepareSingleLineSelectionForNativeComposition(selection) {
    if (!selection || selection.isColumn || selection.start.line !== selection.end.line) {
        return null;
    }

    const { start, end } = selection;
    if (start.column === end.column) return null;

    const targetElement = viewport.querySelector(`.line-text[data-line="${start.line}"]`);
    if (!targetElement || targetElement.getAttribute('contenteditable') !== 'true') {
        return null;
    }

    clearCustomSelectionVisuals();

    if (!setNativeSelectionRangeInElement(targetElement, start.column, end.column)) {
        return null;
    }

    // 한 줄 선택 영역은 직접 지우지 말고 브라우저/IME의 네이티브 replace-composition에 맡긴다.
    // compositionstart 도중 textContent를 바꾸고 캐럿을 다시 잡으면 WebView2/Chrome 한글 IME가
    // 첫 음절을 `ㅍㅗ`처럼 호환 자모 두 글자로 확정하는 경우가 있다.
    selectionController.selection = null;
    selectionController.anchor = { line: start.line, column: start.column };
    state.currentLine = start.line;
    state.currentColumn = start.column + 1;
    state.editingLine = start.line;
    syncCustomSelectionClass();
    reportCursorAndSelection(targetElement);
    return targetElement;
}

function prepareMultilineCompositionHost(selection = normalizeSelection()) {
    const normalized = normalizeSelection(selection);
    if (!normalized || normalized.isColumn || normalized.start.line === normalized.end.line) {
        return null;
    }

    const { start, end } = normalized;
    const targetElement = viewport.querySelector(`.line-text[data-line="${start.line}"]`);
    if (!targetElement || targetElement.getAttribute('contenteditable') !== 'true') {
        return null;
    }

    if (usesMarkdownPreviewEditing(state)) {
        // Keep selection view-only until input starts. The existing rich
        // editable field can host deferred composition without flattening it.
        setCaret(targetElement, start.column, 0, true, false);
        drawEditableSelectionOverlays();
        return targetElement;
    }

    viewport.querySelectorAll('.range-composition-removed-row').forEach(row => {
        row.classList.remove('range-composition-removed-row');
    });
    viewport.querySelectorAll('.line-text[data-range-composition-suffix]').forEach(element => {
        delete element.dataset.rangeCompositionSuffix;
    });

    const alreadyPainted = selectionController.selection?.isFullDocument && !state.inlineLivePreviewEnabled;
    for (const element of viewport.querySelectorAll('.line-text')) {
        const lineNumber = Number(element.dataset.line || 0);
        if (lineNumber < normalized.start.line || lineNumber > normalized.end.line) continue;
        if (element.getAttribute('contenteditable') !== 'true') continue;
        // Select All paints the range before preparing the input host.
        if (!alreadyPainted) {
            const lineText = state.cache.get(lineNumber) ?? lineTextFromElement(element);
            if (!updateGroupedMarkdownElement(element, lineText, state)) element.innerHTML = renderLineContent(lineNumber, lineText);
        }
        if (lineNumber > start.line) {
            element.closest('.line-row')?.classList.add('range-composition-removed-row');
        }
    }

    const text = state.cache.get(start.line) ?? lineTextFromElement(targetElement);
    const startColumn = Math.max(0, Math.min(start.column, text.length));
    // Split the highlighted DOM at the selection boundary instead of rebuilding
    // either side from plain text. Keep the input host outside the token and
    // selection spans so the first IME character remains visible.
    const prefixRange = document.createRange();
    prefixRange.selectNodeContents(targetElement);
    prefixRange.collapse(true);
    const walker = document.createTreeWalker(targetElement, NodeFilter.SHOW_TEXT);
    let remaining = startColumn;
    let node;
    while ((node = walker.nextNode())) {
        if (remaining <= node.length) {
            prefixRange.setEnd(node, remaining);
            break;
        }
        remaining -= node.length;
    }
    const prefix = prefixRange.extractContents();
    const inputHost = document.createElement('span');
    inputHost.className = 'range-composition-input-host';
    const compositionAnchor = document.createTextNode('');
    inputHost.appendChild(compositionAnchor);
    targetElement.prepend(prefix, inputHost);

    const endText = state.cache.get(end.line) ?? '';
    const endColumn = Math.max(0, Math.min(end.column, endText.length));
    targetElement.dataset.rangeCompositionSuffix = endText.slice(endColumn);

    imeController.preparedRangeCompositionLine = start.line;
    state.currentLine = start.line;
    state.currentColumn = startColumn + 1;
    state.editingLine = start.line;

    // 선택 조각과 같은 DOM 경계에 caret을 두면 WebView2가 첫 조합 문자를
    // 투명한 selection-fragment 안에 삽입해 다음 입력 전까지 보이지 않을 수 있다.
    // 별도의 텍스트 앵커 안에 caret을 두어 첫 compositionupdate부터 보이게 한다.
    // 빈 element 경계에 둔 Range는 WebView2가 인접한 selection-fragment 쪽으로
    // 조합 문자를 삽입하는 경우가 있어, 실제 Text 노드에 조합 위치를 고정한다.
    const range = document.createRange();
    range.setStart(compositionAnchor, 0);
    range.collapse(true);
    targetElement.focus({ preventScroll: true });
    const domSelection = window.getSelection();
    if (domSelection) {
        domSelection.removeAllRanges();
        domSelection.addRange(range);
    }
    return targetElement;
}

function beginDeferredRangeComposition(element, selection) {
    const normalized = normalizeSelection(selection);
    if (!normalized || normalized.isColumn || normalized.start.line === normalized.end.line) {
        return null;
    }

    const existing = imeController.rangeComposition;
    if (existing?.deferred &&
        existing.command?.start?.line === normalized.start.line &&
        existing.command?.start?.column === normalized.start.column &&
        existing.command?.end?.line === normalized.end.line &&
        existing.command?.end?.column === normalized.end.column) {
        return existing.hostElement?.isConnected ? existing.hostElement : element;
    }

    const targetElement = element?.getAttribute?.('contenteditable') === 'true'
        ? element
        : viewport.querySelector(`.line-text[data-line="${normalized.start.line}"]`);
    const command = createRangeCompositionEditCommand(normalized);
    imeController.rangeComposition = {
        command,
        lineNumber: command.start.line,
        deferred: true,
        hostElement: targetElement,
        hostBeforeText: targetElement ? lineTextFromElement(targetElement) : (state.cache.get(command.start.line) ?? '')
    };
    document.body.classList.add('range-composition-active');
    return targetElement || element;
}

function commitRangeCompositionResult(pending, targetElement, insertedText, finalText) {
    imeController.rangeComposition = null;
    imeController.preparedRangeCompositionLine = null;
    document.body.classList.remove('range-composition-active');
    state.cache.set(pending.lineNumber, finalText);
    state.cacheVersion++;
    selectionController.selection = null;
    selectionController.anchor = {
        line: pending.lineNumber,
        column: pending.command.caretColumn + insertedText.length
    };
    state.currentLine = pending.lineNumber;
    state.currentColumn = selectionController.anchor.column + 1;
    if (targetElement?.getAttribute?.('contenteditable') === 'true') {
        setNativeSelectionRangeInElement(
            targetElement,
            selectionController.anchor.column,
            selectionController.anchor.column);
    }
    if (!cleanDirtyMarker(pending.lineNumber)) {
        markDirty(pending.lineNumber, 'mod');
    }
    commitRangeCompositionEdit(pending.command, insertedText);
    syncCustomSelectionClass();
    // applyLocalRangeCompositionEdit already removed and renumbered the selected
    // rows in place. A full render here would disconnect the same IME host between
    // the first and second Korean syllables; let the next ordinary viewport update
    // fill any newly visible rows without replacing the active contenteditable.
}

function finishRangeComposition(element, lineNumber, compositionText = '') {
    const pending = imeController.rangeComposition;
    if (!pending || !pending.command) {
        imeController.rangeComposition = null;
        imeController.preparedRangeCompositionLine = null;
        document.body.classList.remove('range-composition-active');
        return false;
    }

    const targetLine = Number(lineNumber || element?.dataset?.line || pending.command.start.line || state.currentLine || 1);
    let targetElement = targetLine === pending.lineNumber && element?.getAttribute?.('contenteditable') === 'true'
        ? element
        : viewport.querySelector(`.line-text[data-line="${pending.lineNumber}"]`);

    if (!targetElement || targetElement.getAttribute?.('contenteditable') !== 'true') {
        targetElement = element && element.getAttribute?.('contenteditable') === 'true' ? element : null;
    }

    const fallbackCompositionText = String(compositionText || '');
    let finalText;
    let insertedText;

    if (pending.deferred) {
        const hostElement = pending.hostElement?.isConnected ? pending.hostElement : targetElement;
        const hostFinalText = hostElement ? lineTextFromElement(hostElement) : pending.hostBeforeText;
        insertedText = fallbackCompositionText || changedTextBetween(pending.hostBeforeText, hostFinalText);
        if (!insertedText && hostFinalText === pending.hostBeforeText) {
            imeController.rangeComposition = null;
            imeController.preparedRangeCompositionLine = null;
            document.body.classList.remove('range-composition-active');
            queueRender(true);
            return true;
        }
        imeController.rangeComposition = null;
        imeController.preparedRangeCompositionLine = null;
        document.body.classList.remove('range-composition-active');

        // compositionend 이벤트 안에서 DOM/Selection을 바꾸면 WebView2 한글 IME가
        // 다음 음절의 첫 자소를 이전 조합에 소모할 수 있다. 이벤트 반환 후 한 번만 확정한다.
        queueMicrotask(() => {
            const committedElement = applyLocalRangeCompositionEdit(pending.command, hostElement);
            const committedText = pending.command.collapsedText.slice(0, pending.command.caretColumn) +
                insertedText +
                pending.command.collapsedText.slice(pending.command.caretColumn);
            if (committedElement?.getAttribute?.('contenteditable') === 'true') {
                committedElement.textContent = committedText;
            }
            commitRangeCompositionResult(pending, committedElement, insertedText, committedText);
        });
        return true;
    } else {
        finalText = targetElement
            ? lineTextFromElement(targetElement)
            : pending.command.collapsedText.slice(0, pending.command.caretColumn) +
                fallbackCompositionText +
                pending.command.collapsedText.slice(pending.command.caretColumn);
        insertedText = finalText !== pending.command.collapsedText
            ? changedTextBetween(pending.command.collapsedText, finalText)
            : fallbackCompositionText;
    }

    commitRangeCompositionResult(pending, targetElement, insertedText, finalText);

    return true;
}

function replaceSelectionForCompositionStart(element, markPendingImeStart = true) {
    const selection = compositionSelectionRange();
    if (!selection || selection.isColumn) {
        return element;
    }

    const nativeCompositionElement = prepareSingleLineSelectionForNativeComposition(selection);
    if (nativeCompositionElement) {
        return nativeCompositionElement;
    }

    // DOM은 IME 호스트를 유지하기 위해 즉시 접지만, C# 문서 모델에는 아직
    // 아무 메시지도 보내지 않는다. compositionend에서 rangeEdit 한 건만 확정한다.
    const command = createRangeCompositionEditCommand(selection);
    const targetElement = applyLocalRangeCompositionEdit(command, element);
    imeController.rangeComposition = {
        command,
        lineNumber: command.start.line
    };

    if (markPendingImeStart && targetElement && targetElement.getAttribute?.('contenteditable') === 'true') {
        beginPendingImeSelectionCollapse(targetElement, command.start.line, command.caretColumn);
    }
    return targetElement || element;
}

function changedTextBetween(beforeText, afterText) {
    const before = String(beforeText ?? '');
    const after = String(afterText ?? '');
    let prefix = 0;
    while (prefix < before.length &&
        prefix < after.length &&
        before[prefix] === after[prefix]) {
        prefix++;
    }

    let beforeEnd = before.length;
    let afterEnd = after.length;
    while (beforeEnd > prefix &&
        afterEnd > prefix &&
        before[beforeEnd - 1] === after[afterEnd - 1]) {
        beforeEnd--;
        afterEnd--;
    }

    return after.slice(prefix, afterEnd);
}

function columnCompositionBounds(selection) {
    const normalized = normalizeSelection(selection);
    if (!normalized || !normalized.isColumn) return null;
    const startLine = Math.min(normalized.start.line, normalized.end.line);
    const endLine = Math.max(normalized.start.line, normalized.end.line);
    const startCol = Math.min(normalized.start.column, normalized.end.column);
    const endCol = Math.max(normalized.start.column, normalized.end.column);
    return { startLine, endLine, startCol, endCol };
}

function isLineInColumnComposition(lineNumber) {
    const pending = imeController.columnComposition;
    const bounds = pending ? columnCompositionBounds(pending.selection) : null;
    if (!bounds) return false;
    return lineNumber >= bounds.startLine && lineNumber <= bounds.endLine;
}

function updateVisibleLineTextDuringComposition(lineNumber, text, preserveElement = null) {
    const element = viewport.querySelector(`.line-text[data-line="${lineNumber}"]`);
    if (!element || element === preserveElement || element.getAttribute('contenteditable') !== 'true') return;
    if (!updateGroupedMarkdownElement(element, text, state)) element.innerHTML = renderLineContent(lineNumber, text);
}

function buildColumnCompositionLine(baseText, startCol, endCol, insertedText) {
    const originalText = String(baseText ?? '');
    const sCol = Math.max(0, Math.min(startCol, originalText.length));
    const eCol = Math.max(0, Math.min(endCol, originalText.length));
    return originalText.slice(0, sCol) + String(insertedText ?? '') + originalText.slice(eCol);
}

function applyColumnCompositionPreview(element, insertedText) {
    const pending = imeController.columnComposition;
    const bounds = pending ? columnCompositionBounds(pending.selection) : null;
    if (!pending || !bounds) return false;

    let changed = false;
    const previewText = String(insertedText ?? '');

    for (let line = bounds.startLine; line <= bounds.endLine; line++) {
        const baseText = pending.baseLines.get(line) ?? '';
        const nextText = buildColumnCompositionLine(baseText, bounds.startCol, bounds.endCol, previewText);
        state.cache.set(line, nextText);
        pending.lastPreviewLines.set(line, nextText);
        updateVisibleLineTextDuringComposition(line, nextText, element);
        changed = true;
    }

    if (changed) {
        state.cacheVersion++;
        if (state.wordWrap) {
            measureRenderedRows(false);
        }
        drawEditableSelectionOverlays();
    }

    return changed;
}

function updateColumnCompositionPreview(element) {
    const pending = imeController.columnComposition;
    if (!pending || !element || element.getAttribute('contenteditable') !== 'true') return false;

    const finalText = lineTextFromElement(element);
    const insertedText = changedTextBetween(pending.beforeText, finalText);
    return applyColumnCompositionPreview(element, insertedText);
}

function restoreColumnCompositionBase(pending, preserveElement = null) {
    const bounds = pending ? columnCompositionBounds(pending.selection) : null;
    if (!pending || !bounds) return;

    for (let line = bounds.startLine; line <= bounds.endLine; line++) {
        const baseText = pending.baseLines.get(line) ?? '';
        state.cache.set(line, baseText);
        updateVisibleLineTextDuringComposition(line, baseText, preserveElement);
    }

    state.cacheVersion++;
}

function beginColumnComposition(element) {
    const selection = activeColumnSelection();
    const bounds = selection ? columnCompositionBounds(selection) : null;
    if (!bounds || !element || element.getAttribute('contenteditable') !== 'true') {
        imeController.columnComposition = null;
        return false;
    }

    const lineNumber = Number(element.dataset.line || state.currentLine || 1);
    const baseLines = new Map();
    for (let line = bounds.startLine; line <= bounds.endLine; line++) {
        if (line === lineNumber) {
            baseLines.set(line, lineTextFromElement(element));
        } else {
            baseLines.set(line, state.cache.get(line) ?? '');
        }
    }

    imeController.columnComposition = {
        selection: cloneEditorSelection(selection),
        lineNumber,
        beforeText: baseLines.get(lineNumber) ?? lineTextFromElement(element),
        caretColumn: getCaretOffset(element),
        baseLines,
        lastPreviewLines: new Map()
    };
    return true;
}

function finishColumnComposition(element, lineNumber) {
    const pending = imeController.columnComposition;
    if (!pending || !pending.selection || !element || element.getAttribute('contenteditable') !== 'true') {
        imeController.columnComposition = null;
        return false;
    }

    const targetLine = Number(lineNumber || element.dataset.line || pending.lineNumber || state.currentLine || 1);
    if (targetLine !== pending.lineNumber) {
        restoreColumnCompositionBase(pending, element);
        imeController.columnComposition = null;
        return false;
    }

    const finalText = lineTextFromElement(element);
    const insertedText = changedTextBetween(pending.beforeText, finalText);
    const originalSelection = cloneEditorSelection(pending.selection);
    const changed = insertedText.length > 0 || finalText !== pending.beforeText;

    restoreColumnCompositionBase(pending, element);
    imeController.columnComposition = null;

    if (changed) {
        replaceColumnSelectionWith(originalSelection, insertedText, true);
        queueRender(true);
    } else {
        selectionController.selection = originalSelection;
        selectionController.anchor = originalSelection.start;
        syncCustomSelectionClass();
        queueRender(true);
        setTimeout(() => focusLine(state.currentLine, Math.max(0, state.currentColumn - 1)), 0);
    }

    return true;
}

    let textareaBypassNode = null;
    let bypassSelection = null;
    let bypassPrefix = '';
    let bypassSuffix = '';
    let bypassStartLine = 1;
    let bypassStartColumn = 0;
    let isBypassCompositionActive = false;
    let bypassEditCommand = null;
    let bypassUndoTransactionActive = false;

    function beginBypassUndoTransaction() {
        if (bypassUndoTransactionActive) return;
        post({ type: 'editTransactionStarted' });
        bypassUndoTransactionActive = true;
    }

    function endBypassUndoTransaction() {
        if (!bypassUndoTransactionActive) return;
        post({ type: 'editTransactionEnded' });
        bypassUndoTransactionActive = false;
    }

    function getOrCreateBypassTextarea() {
        if (!textareaBypassNode) {
            textareaBypassNode = document.createElement('textarea');
            textareaBypassNode.id = 'ime-bypass-textarea';
            textareaBypassNode.setAttribute('wrap', 'off');
            textareaBypassNode.autocomplete = 'off';
            textareaBypassNode.autocapitalize = 'off';
            textareaBypassNode.spellcheck = false;
            textareaBypassNode.style.cssText = `
                position: absolute;
                width: 1px;
                min-width: 1px;
                height: 1px;
                opacity: 0;
                pointer-events: none;
                border: none;
                padding: 0;
                margin: 0;
                outline: none;
                resize: none;
                overflow: hidden;
                background: transparent;
                color: transparent;
                caret-color: transparent;
                font-family: var(--font-family);
                font-size: var(--font-size);
                line-height: var(--line-height);
                white-space: pre;
                overflow-wrap: normal;
                word-break: normal;
                z-index: -1000;
            `;
            const host = document.getElementById('editor-host') || document.body;
            host.appendChild(textareaBypassNode);

            textareaBypassNode.addEventListener('compositionstart', onBypassCompositionStart);
            textareaBypassNode.addEventListener('compositionupdate', onBypassCompositionUpdate);
            textareaBypassNode.addEventListener('compositionend', onBypassCompositionEnd);
            textareaBypassNode.addEventListener('input', onBypassInput);
            textareaBypassNode.addEventListener('keydown', onBypassKeyDown);
            textareaBypassNode.addEventListener('blur', onBypassBlur);
        }
        return textareaBypassNode;
    }

    function setBypassCursor(column) {
        const numericColumn = Number(column);
        const safeColumn = Math.max(0, Number.isFinite(numericColumn) ? numericColumn : 0);
        imeController.bypassCursorLine = bypassStartLine;
        imeController.bypassCursorColumn = safeColumn;
        state.currentLine = bypassStartLine;
        state.currentColumn = safeColumn + 1;
        state.editingLine = bypassStartLine;
    }

    function clearBypassCursor() {
        imeController.bypassCursorLine = null;
        imeController.bypassCursorColumn = null;
    }

    function syncBypassTextareaPosition(element, anchorColumn = bypassStartColumn) {
        if (!textareaBypassNode || !element || element.getAttribute?.('contenteditable') !== 'true') return;

        const anchorRect = caretRectForOffset(element, anchorColumn);
        const elementRect = element.getBoundingClientRect();
        const host = document.getElementById('editor-host') || document.body;
        const hostRect = host.getBoundingClientRect();
        const scrollRect = scrollContainer.getBoundingClientRect();
        const styles = window.getComputedStyle(element);
        const parsedLineHeight = Number.parseFloat(styles.lineHeight);
        const height = Math.max(1, anchorRect?.height || (Number.isFinite(parsedLineHeight) ? parsedLineHeight : viewportController.lineHeight));
        const left = anchorRect?.left ?? elementRect.left;
        const top = anchorRect?.top ?? elementRect.top;
        const rightLimit = Math.max(hostRect.right, scrollRect.right);
        const width = Math.max(32, rightLimit - left);

        textareaBypassNode.style.left = `${left - hostRect.left}px`;
        textareaBypassNode.style.top = `${top - hostRect.top}px`;
        textareaBypassNode.style.width = `${Math.ceil(width)}px`;
        textareaBypassNode.style.height = `${Math.ceil(height)}px`;
        textareaBypassNode.style.fontFamily = styles.fontFamily;
        textareaBypassNode.style.fontSize = styles.fontSize;
        textareaBypassNode.style.fontWeight = styles.fontWeight;
        textareaBypassNode.style.fontStyle = styles.fontStyle;
        textareaBypassNode.style.letterSpacing = styles.letterSpacing;
        textareaBypassNode.style.lineHeight = Number.isFinite(parsedLineHeight)
            ? `${parsedLineHeight}px`
            : `${height}px`;
        textareaBypassNode.style.tabSize = styles.tabSize || String(state.tabSize || 4);
    }

    function collapseEditorSelectionForBypass() {
        if (!bypassSelection) return;

        beginBypassUndoTransaction();
        bypassEditCommand = createRangeCompositionEditCommand(bypassSelection);
        const row = viewport.querySelector(`.line-row[data-line="${bypassEditCommand.start.line}"]`);
        const element = row ? row.querySelector('.line-text') : null;
        applyLocalRangeCompositionEdit(bypassEditCommand, element);
        bypassSelection = null;
    }

    function onBypassCompositionStart(e) {
        if (!imeController.beginComposition(ImePhase.TextareaBypassComposition, bypassStartLine)) return;
        state.editingLine = bypassStartLine;
        isBypassCompositionActive = true;
        collapseEditorSelectionForBypass();
    }

    function onBypassCompositionUpdate(e) {
        if (!imeController.updateComposition()) return;
        const val = e.data || '';
        updateEditorText(val, true);
    }

    function onBypassInput(e) {
        if (!isBypassCompositionActive && !bypassSelection) return;
        if (bypassSelection) {
            collapseEditorSelectionForBypass();
        }
        const val = textareaBypassNode.value;
        updateEditorText(val, isBypassCompositionActive);
    }

    function onBypassCompositionEnd(e) {
        imeController.beginCommit();
        isBypassCompositionActive = false;
        const val = e.data !== undefined ? (textareaBypassNode.value || e.data) : textareaBypassNode.value;
        updateEditorText(val, false);
        endBypassUndoTransaction();
        imeController.completeCommit(true);
    }

    function onBypassKeyDown(e) {
        if (!isBypassCompositionActive) {
            // Copy must reach the document-level shortcut handler. Swallowing it
            // here leaves the clipboard untouched because nothing is re-dispatched
            // (the textarea itself is the active element) and this host keeps
            // focus while a live preview selection is dragged, since pointerdown
            // prevents the focus change. Pass it through without committing text
            // or moving focus so the existing selection is copied.
            if (e.ctrlKey && !e.altKey && !e.shiftKey && !e.metaKey &&
                (e.code === 'KeyC' || String(e.key || '').toLowerCase() === 'c')) {
                return;
            }
            const val = textareaBypassNode.value;
            
            if (bypassSelection) {
                bypassSelection = null;
                imeController.cancelComposition();
                imeController.completeCommit();
                imeController.bypassStartLine = null;
                clearBypassCursor();
                const activeLine = viewport.querySelector(`.line-text[data-line="${state.currentLine}"]`);
                if (activeLine) {
                    activeLine.focus({ preventScroll: true });
                }
            } else {
                updateEditorText(val, false);
                endBypassUndoTransaction();
                const newCaretCol = bypassStartColumn + val.length;
                imeController.cancelComposition();
                imeController.completeCommit();
                imeController.bypassStartLine = null;
                clearBypassCursor();
                focusLine(bypassStartLine, newCaretCol);
            }
            
            const active = document.activeElement;
            if (active && active !== textareaBypassNode) {
                const initOpts = {
                    key: e.key,
                    code: e.code,
                    keyCode: e.keyCode,
                    which: e.which,
                    ctrlKey: e.ctrlKey,
                    shiftKey: e.shiftKey,
                    altKey: e.altKey,
                    metaKey: e.metaKey,
                    bubbles: true,
                    cancelable: true
                };
                active.dispatchEvent(new KeyboardEvent('keydown', initOpts));
            }
            e.preventDefault();
            e.stopPropagation();
        }
    }
 
    function onBypassBlur(e) {
        if (imeController.textareaBypassActive) {
            const val = textareaBypassNode.value;
            if (bypassSelection) {
                bypassSelection = null;
            } else {
                updateEditorText(val, false);
                endBypassUndoTransaction();
            }
            imeController.cancelComposition();
            imeController.completeCommit();
            imeController.bypassStartLine = null;
            clearBypassCursor();
            drawEditableSelectionOverlays();
        }
    }

    function cancelImeBypassTextarea() {
        if (isBypassCompositionActive || imeController.isComposing) {
            return false;
        }

        const wasActive = !!(imeController.textareaBypassActive || bypassSelection || document.activeElement === textareaBypassNode);
        if (textareaBypassNode) {
            textareaBypassNode.value = '';
        }

        bypassSelection = null;
        bypassEditCommand = null;
        bypassPrefix = '';
        bypassSuffix = '';
        imeController.cancelComposition();
        imeController.completeCommit();
        imeController.bypassStartLine = null;
        clearBypassCursor();
        endBypassUndoTransaction();
        return wasActive;
    }

    function updateEditorText(val, isComposing) {
        const nextText = bypassPrefix + val + bypassSuffix;
        const previousText = state.cache.get(bypassStartLine) ?? '';
        const cursorColumn = bypassStartColumn + String(val ?? '').length;
        setBypassCursor(cursorColumn);
        state.cache.set(bypassStartLine, nextText);
        state.cacheVersion++;

        if (!isComposing) {
            if (bypassEditCommand) {
                commitRangeCompositionEdit(bypassEditCommand, val);
                bypassEditCommand = null;
            } else if (previousText !== nextText) {
                post({ type: 'lineChanged', lineNumber: bypassStartLine, text: nextText });
                post({ type: 'contentChanged' });
            }
        }
        
        const element = viewport.querySelector(`.line-text[data-line="${bypassStartLine}"]`);
        if (element) {
            if (!updateGroupedMarkdownElement(element, nextText, state)) element.innerHTML = renderLineContent(bypassStartLine, nextText);
            syncBypassTextareaPosition(element, bypassStartColumn);
            drawEditableSelectionOverlays();
        }
        
        if (state.wordWrap) {
            measureRenderedRows(false);
        }

        reportCursorAndSelection();
    }

    function focusImeBypassTextarea() {
        const selection = normalizeSelection();
        if (selection && selection.start.line !== selection.end.line && !selection.isColumn && !selectionController.isSelecting) {
            const textarea = getOrCreateBypassTextarea();
            const shouldRefreshBypass = state.isSplitView || document.activeElement !== textarea;
            if (shouldRefreshBypass) {
                bypassSelection = cloneEditorSelection(selection);
                bypassEditCommand = null;
                bypassStartLine = selection.start.line;
                bypassStartColumn = selection.start.column;
                
                const prefix = (state.cache.get(bypassStartLine) ?? '').slice(0, bypassStartColumn);
                const suffix = (state.cache.get(selection.end.line) ?? '').slice(selection.end.column);
                bypassPrefix = prefix;
                bypassSuffix = suffix;
                
                textarea.value = '';
                if (!imeController.activateTextareaBypass(bypassStartLine)) return false;
                imeController.bypassStartLine = bypassStartLine;
                setBypassCursor(bypassStartColumn);
                
                const row = viewport.querySelector(`.line-row[data-line="${bypassStartLine}"]`);
                if (row) {
                    const textElement = row.querySelector('.line-text');
                    if (textElement) {
                        syncBypassTextareaPosition(textElement, bypassStartColumn);
                    }
                }
                drawEditableSelectionOverlays();
                
                if (document.activeElement !== textarea) {
                    textarea.focus();
                }
                return true;
            }
        }

        return false;
    }

    return {
        beginDeferredRangeComposition,
        beginColumnComposition,
        cancelImeBypassTextarea,
        focusImeBypassTextarea,
        changedTextBetween,
        clearPendingImeSelectionCollapse,
        finishColumnComposition,
        finishRangeComposition,
        isLineInColumnComposition,
        isPendingImeSelectionCollapseFor,
        prepareMultilineCompositionHost,
        replaceSelectionForCompositionStart,
        updateColumnCompositionPreview
    };
}
