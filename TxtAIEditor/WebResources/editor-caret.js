import {
    compressedScrollMetrics,
    foldingController,
    imeController,
    lineHeightFor,
    lineAt,
    lineTop,
    orderedRange,
    queueRender,
    reportCursorAndSelection,
    revealFoldedLine,
    selectionController,
    state,
    syncCustomSelectionClass,
    usesFullDocumentRender,
    usesCompressedScroll,
    visualScrollDeltaToScrollTopDelta,
    viewportController
} from './editor-core.js';
import { scrollContainer, viewport } from './editor-dom.js';
import { ensureMarkdownPreviewCaretAnchors, markdownPreviewTextPosition, usesMarkdownPreviewEditing } from './editor-markdown-preview-edit.js';
import {
    drawEditableSelectionOverlays,
    normalizeSelection
} from './editor-selection.js';

let caretVisualAffinity = null;
let pendingInputCaretReveal = null;
let previewInputScrollAnchor = null;
let previewInputScrollRestore = null;

function clearInputScrollAnchor() {
    pendingInputCaretReveal = null;
    previewInputScrollAnchor = null;
    if (state.editScrollRestore === previewInputScrollRestore) state.editScrollRestore = null;
    previewInputScrollRestore = null;
}

document.addEventListener('pointerdown', () => {
    caretVisualAffinity = null;
    clearInputScrollAnchor();
}, true);
document.addEventListener('wheel', clearInputScrollAnchor, { capture: true, passive: true });

function hasUpstreamCaretAffinity(element, offset) {
    const selection = window.getSelection();
    return caretVisualAffinity?.line === Number(element.dataset.line) &&
        caretVisualAffinity.column === offset &&
        selection?.focusNode === caretVisualAffinity.node &&
        selection?.focusOffset === caretVisualAffinity.offset;
}

function lineTextFromElement(element) {
    const onlyTextNode = element?.childNodes?.length === 1 &&
        element.firstChild?.nodeType === Node.TEXT_NODE
        ? element.firstChild
        : null;
    const text = onlyTextNode ? (onlyTextNode.nodeValue || '') : (element?.textContent || '');
    return text.includes('\u00a0') ? text.replace(/\u00a0/g, ' ') : text;
}

function makeEditablePlainText(element, caretColumn = null, restoreCaret = true) {
    if (!element || element.getAttribute('contenteditable') !== 'true') return null;
    const text = lineTextFromElement(element);
    const column = caretColumn === null
        ? getCaretOffset(element)
        : Math.max(0, Math.min(Number(caretColumn || 0), text.length));
    const lineNumber = Number(element.dataset.line || state.currentLine || 1);
    state.editingLine = lineNumber;

    // Preserve the native editable subtree, especially before compositionstart.
    if (usesMarkdownPreviewEditing(state) || element.dataset.markdownPreviewLine === 'table') {
        if (restoreCaret && caretColumn !== null && !imeController.isComposing) setCaret(element, column);
        return { text, column };
    }

    const needsFlatten = element.childNodes.length !== 1 ||
        element.firstChild?.nodeType !== Node.TEXT_NODE ||
        element.textContent !== text;
    if (needsFlatten) {
        element.textContent = text;
    }

    if (restoreCaret && (needsFlatten || caretColumn !== null)) {
        setCaret(element, column);
    }
    return { text, column };
}

function getCaretOffset(element) {
    const selection = window.getSelection();
    if (!selection || selection.rangeCount === 0) return 0;
    const range = selection.getRangeAt(0);
    if (!element.contains(range.startContainer)) return 0;

    const onlyTextNode = element.childNodes.length === 1 &&
        element.firstChild?.nodeType === Node.TEXT_NODE
        ? element.firstChild
        : null;
    if (onlyTextNode && range.startContainer === onlyTextNode) {
        return Math.max(0, Math.min(range.startOffset, onlyTextNode.nodeValue?.length || 0));
    }
    if (onlyTextNode && range.startContainer === element) {
        return range.startOffset <= 0 ? 0 : (onlyTextNode.nodeValue?.length || 0);
    }

    return offsetFromNodeInElement(element, range.startContainer, range.startOffset);
}

function offsetFromNodeInElement(element, node, offset) {
    if (!element || !node || !element.contains(node)) return 0;
    const before = document.createRange();
    before.selectNodeContents(element);
    try {
        before.setEnd(node, offset);
        return before.toString().length;
    } catch {
        return 0;
    }
}

function inputRangeInElement(event, element) {
    if (!element || typeof event.getTargetRanges !== 'function') return null;
    const ranges = event.getTargetRanges();
    if (!ranges || ranges.length === 0) return null;
    const range = ranges[0];
    if (!element.contains(range.startContainer) || !element.contains(range.endContainer)) {
        return null;
    }
    const start = offsetFromNodeInElement(element, range.startContainer, range.startOffset);
    const end = offsetFromNodeInElement(element, range.endContainer, range.endOffset);
    return { start: Math.min(start, end), end: Math.max(start, end) };
}

function lineElementFromDomNode(node) {
    if (!node) return null;
    if (node.nodeType === Node.ELEMENT_NODE && node.closest) {
        return node.closest('.line-text');
    }
    return node.parentElement?.closest?.('.line-text') || null;
}

function editorPositionFromDomPosition(node, offset) {
    const element = lineElementFromDomNode(node);
    if (!element || element.getAttribute('contenteditable') !== 'true') return null;

    const line = Number(element.dataset.line || 0);
    if (!line) return null;

    const text = lineTextFromElement(element);
    const column = Math.max(0, Math.min(offsetFromNodeInElement(element, node, offset), text.length));
    return { line, column };
}

function nativeEditorSelectionRange() {
    const domSelection = window.getSelection();
    if (!domSelection || domSelection.rangeCount === 0 || domSelection.isCollapsed) return null;

    const range = domSelection.getRangeAt(0);
    const start = editorPositionFromDomPosition(range.startContainer, range.startOffset);
    const end = editorPositionFromDomPosition(range.endContainer, range.endOffset);
    if (!start || !end) return null;

    const ordered = orderedRange({ start, end });
    if (ordered.start.line === ordered.end.line && ordered.start.column === ordered.end.column) {
        return null;
    }
    return ordered;
}

function compositionSelectionRange(includeNativeSelection = true) {
    const customSelection = normalizeSelection();
    if (customSelection && !customSelection.isColumn &&
        (customSelection.start.line !== customSelection.end.line ||
            customSelection.start.column !== customSelection.end.column)) {
        return customSelection;
    }

    if (!includeNativeSelection || imeController.isComposing) {
        return null;
    }

    return nativeEditorSelectionRange();
}

function getCaretOffsetFromPoint(element, clientX, clientY) {
    const textLength = lineTextFromElement(element).length;
    // A block heading or a full-width editable row can return its opening
    // boundary from native hit-testing when the pointer is in the empty area.
    // Compare with the actual final caret, rather than the row's box width.
    const endRect = caretRectForOffset(element, textLength, clientY);
    if (element.dataset.markdownPreviewLine !== 'table' && endRect?.height > 0 && clientY >= endRect.top && clientY <= endRect.bottom &&
        clientX >= endRect.right) return textLength;
    let range = null;
    if (document.caretRangeFromPoint) {
        range = document.caretRangeFromPoint(clientX, clientY);
    } else if (document.caretPositionFromPoint) {
        const position = document.caretPositionFromPoint(clientX, clientY);
        if (position) {
            range = document.createRange();
            range.setStart(position.offsetNode, position.offset);
        }
    }

    if (range && element.contains(range.startContainer)) {
        const onlyTextNode = element.childNodes.length === 1 &&
            element.firstChild?.nodeType === Node.TEXT_NODE
            ? element.firstChild
            : null;
        if (onlyTextNode && range.startContainer === onlyTextNode) {
            return Math.max(0, Math.min(range.startOffset, onlyTextNode.nodeValue?.length || 0));
        }
        if (onlyTextNode && range.startContainer === element) {
            return range.startOffset <= 0 ? 0 : (onlyTextNode.nodeValue?.length || 0);
        }

        const before = range.cloneRange();
        before.selectNodeContents(element);
        before.setEnd(range.startContainer, range.startOffset);
        return before.toString().length;
    }

    const rect = element.getBoundingClientRect();
    if (clientX <= rect.left) return 0;
    if (clientX >= rect.right) return textLength;
    return Math.round(((clientX - rect.left) / Math.max(1, rect.width)) * textLength);
}

function lineElementAtHeight(row, clientY) {
    const elements = row.querySelectorAll('.line-text');
    let best = elements[0] || null;
    let bestDistance = Infinity;
    for (const element of elements) {
        const fragments = Array.from(element.getClientRects());
        if (!fragments.length) fragments.push(element.getBoundingClientRect());
        for (const rect of fragments) {
            if (rect.height <= 0) continue;
            const distance = Math.max(rect.top - clientY, clientY - rect.bottom, 0) +
                Math.abs(clientY - (rect.top + rect.bottom) / 2) * 0.001;
            if (distance < bestDistance) {
                best = element;
                bestDistance = distance;
            }
        }
    }
    return best;
}

function lineElementFromEvent(event) {
    const target = event.target;
    if (target?.closest) {
        return target.closest('.line-text');
    }
    return target?.parentElement?.closest?.('.line-text') || null;
}

const SCROLLBAR_FALLBACK_SIZE = 10;

function isPointOnScrollContainerScrollbar(clientX, clientY) {
    if (!Number.isFinite(clientX) || !Number.isFinite(clientY)) return false;

    const rect = scrollContainer.getBoundingClientRect();
    if (clientX < rect.left || clientX > rect.right || clientY < rect.top || clientY > rect.bottom) {
        return false;
    }

    const hasHorizontalScrollbar = scrollContainer.scrollWidth > scrollContainer.clientWidth + 1;
    const hasVerticalScrollbar = scrollContainer.scrollHeight > scrollContainer.clientHeight + 1;
    const horizontalSize = hasHorizontalScrollbar
        ? Math.max(rect.height - scrollContainer.clientHeight, SCROLLBAR_FALLBACK_SIZE)
        : 0;
    const verticalSize = hasVerticalScrollbar
        ? Math.max(rect.width - scrollContainer.clientWidth, SCROLLBAR_FALLBACK_SIZE)
        : 0;

    return (horizontalSize > 0 && clientY >= rect.bottom - horizontalSize) ||
        (verticalSize > 0 && clientX >= rect.right - verticalSize);
}

function positionFromPointer(event) {
    if (isPointOnScrollContainerScrollbar(event.clientX, event.clientY)) return null;

    let element = lineElementFromEvent(event);
    if (!element) {
        const hit = document.elementFromPoint(event.clientX, event.clientY);
        const row = hit?.closest?.('.line-row');
        if (row) {
            element = hit.closest?.('.line-text') || lineElementAtHeight(row, event.clientY);
        }
        if (!element) {
            const rows = viewport.querySelectorAll('.line-row');
            if (rows.length === 0) return null;
            let bestRow = rows[0];
            let bestDist = Infinity;
            for (const r of rows) {
                const rect = r.getBoundingClientRect();
                if (rect.height <= 0) continue;
                const dist = Math.max(rect.top - event.clientY, event.clientY - rect.bottom, 0);
                if (dist < bestDist) {
                    bestDist = dist;
                    bestRow = r;
                }
            }
            element = lineElementAtHeight(bestRow, event.clientY);
        }
    }
    if (!element) return null;
    const line = Number(element.dataset.line || 1);
    const textLength = (state.cache.get(line) ?? lineTextFromElement(element)).length;
    if (element.dataset.markdownPreviewLine !== 'table' && line >= state.lineCount && event.clientY >= element.getBoundingClientRect().bottom) {
        return { line, column: textLength, element };
    }
    const column = Math.max(0, Math.min(getCaretOffsetFromPoint(element, event.clientX, event.clientY), textLength));
    return { line, column, element };
}

function isWordCharacter(char) {
    return /[\p{L}\p{N}_-]/u.test(char || '');
}

function wordRangeAtColumn(text, column) {
    const value = String(text ?? '');
    if (!value) return null;

    let index = Math.max(0, Math.min(column, value.length - 1));
    if (!isWordCharacter(value[index]) && index > 0 && isWordCharacter(value[index - 1])) {
        index--;
    }
    if (!isWordCharacter(value[index])) return null;

    let start = index;
    let end = index + 1;
    while (start > 0 && isWordCharacter(value[start - 1])) start--;
    while (end < value.length && isWordCharacter(value[end])) end++;
    return start < end ? { start, end } : null;
}

function selectWordAtPointer(event, resolvedPosition = null) {
    if (imeController.isCompositionActive) return false;
    const position = resolvedPosition || positionFromPointer(event);
    if (!position) return false;

    const text = state.cache.get(position.line) ?? lineTextFromElement(position.element);
    const wordRange = wordRangeAtColumn(text, position.column);
    if (!wordRange) return false;

    selectionController.anchor = { line: position.line, column: wordRange.start };
    selectionController.selection = {
        start: { line: position.line, column: wordRange.start },
        end: { line: position.line, column: wordRange.end }
    };
    state.currentLine = position.line;
    state.currentColumn = wordRange.end + 1;
    if ((usesMarkdownPreviewEditing(state) || position.element.dataset.markdownPreviewLine === 'table') &&
        position.element.getAttribute('contenteditable') === 'true') {
        syncCustomSelectionClass();
        setCaret(position.element, wordRange.end, 0, true, false);
        setNativeSelectionRangeInElement(position.element, wordRange.start, wordRange.end);
        drawEditableSelectionOverlays();
    } else {
        queueRender(true);
        setTimeout(() => focusLine(position.line, wordRange.end), 0);
    }
    reportCursorAndSelection(position.element);
    return true;
}

function setCaret(element, offset, scrollMargin = 0, includeSelectionReport = true, revealHorizontally = true, affinity = null) {
    const upstream = affinity === 'upstream' || (affinity === null &&
        caretVisualAffinity?.line === Number(element.dataset.line) && caretVisualAffinity.column === offset);
    const oldActiveElement = document.activeElement?.closest?.('.line-text');
    const oldActiveLine = oldActiveElement ? Number(oldActiveElement.dataset.line || 0) : null;

    const previousEditingLine = state.editingLine;
    state.editingLine = Number(element.dataset.line || state.currentLine || 1);
    const fullDocumentEditingRowPatched = updateFullDocumentEditingRow(
        previousEditingLine,
        state.editingLine);
    if (state.inlineLivePreviewEnabled && state.inlineLivePreviewSourceLine) {
        state.inlineLivePreviewSourceLine = state.editingLine;
    }
    if (!imeController.isComposing) ensureMarkdownPreviewCaretAnchors(element);
    const previewPosition = markdownPreviewTextPosition(element, offset,
        offset < getCaretOffset(element) ? -1 : 1);
    const contentEditor = (previewPosition?.node.nodeType === Node.ELEMENT_NODE ? previewPosition.node : previewPosition?.node.parentElement)?.closest('.md-preview-content[contenteditable="true"]');
    (contentEditor || element).focus({ preventScroll: true });
    const selection = window.getSelection();
    const range = document.createRange();
    let remaining = Math.max(0, offset);

    function walk(node) {
        if (node.nodeType === Node.TEXT_NODE) {
            if (remaining <= node.textContent.length) {
                range.setStart(node, remaining);
                range.collapse(true);
                return true;
            }
            remaining -= node.textContent.length;
            return false;
        }

        for (const child of node.childNodes) {
            if (walk(child)) return true;
        }
        return false;
    }

    if (previewPosition) {
        range.setStart(previewPosition.node, previewPosition.offset);
        range.collapse(true);
    } else if (!walk(element)) {
        range.selectNodeContents(element);
        range.collapse(false);
    }

    selection.removeAllRanges();
    selection.addRange(range);
    if (upstream && offset > 0 && typeof selection.modify === 'function') {
        // A collapsed Range loses the upstream side of a soft wrap. Moving to
        // the visual line end preserves that side in Chromium's native caret.
        const previous = textPositionForOffset(element, offset - 1);
        selection.collapse(previous.node, previous.offset);
        selection.modify('move', 'forward', 'lineboundary');
        if (getCaretOffset(element) !== offset) {
            selection.removeAllRanges();
            selection.addRange(range);
        }
    }
    caretVisualAffinity = upstream ? {
        line: Number(element.dataset.line), column: offset,
        node: selection.focusNode, offset: selection.focusOffset
    } : null;
    if (revealHorizontally) {
        revealCaretHorizontally(element, offset);
    }

    if (state.alignCaretToY !== null && state.alignCaretToY !== undefined) {
        const clickY = state.alignCaretToY;
        state.alignCaretToY = null;
        const caretRect = caretRectForOffset(element, offset);
        if (caretRect) {
            const caretCenter = caretRect.top + caretRect.height / 2;
            const scrollDiff = caretCenter - clickY;
            const maxScroll = Math.max(0, scrollContainer.scrollHeight - scrollContainer.clientHeight);
            scrollContainer.scrollTop = Math.min(maxScroll, Math.max(
                0,
                scrollContainer.scrollTop + visualScrollDeltaToScrollTopDelta(scrollDiff)));
        }
    } else if (scrollMargin > 0) {
        const containerRect = scrollContainer.getBoundingClientRect();
        const caretRect = caretRectForOffset(element, offset);
        if (caretRect) {
            const maxScroll = Math.max(0, scrollContainer.scrollHeight - scrollContainer.clientHeight);
            if (caretRect.bottom > containerRect.bottom - scrollMargin) {
                scrollContainer.scrollTop = Math.min(
                    maxScroll,
                    scrollContainer.scrollTop + visualScrollDeltaToScrollTopDelta(
                        caretRect.bottom - (containerRect.bottom - scrollMargin)));
            } else if (caretRect.top < containerRect.top + scrollMargin) {
                scrollContainer.scrollTop = Math.max(
                    0,
                    scrollContainer.scrollTop - visualScrollDeltaToScrollTopDelta(
                        (containerRect.top + scrollMargin) - caretRect.top));
            }
        }
    }

    reportCursorAndSelection(element, getCaretOffset(element), includeSelectionReport);

    const preserveSelectionInputContext = selectionController.isSelecting || !!selectionController.selection?.isColumn;
    if (oldActiveLine !== null && oldActiveLine !== state.editingLine && !preserveSelectionInputContext) {
        if (!fullDocumentEditingRowPatched) {
            queueRender(!usesMarkdownPreviewEditing(state));
        }
    } else {
        drawEditableSelectionOverlays();
    }
}

function revealCaretHorizontally(element, offset) {
    if (!element || state.wordWrap) return;

    const caretRect = caretRectForOffset(element, offset);
    if (!caretRect) return;

    const containerRect = scrollContainer.getBoundingClientRect();
    const margin = 24;
    const leftLimit = containerRect.left + margin;
    const rightLimit = containerRect.right - margin;

    if (caretRect.right > rightLimit) {
        scrollContainer.scrollLeft += caretRect.right - rightLimit;
    } else if (caretRect.left < leftLimit) {
        scrollContainer.scrollLeft = Math.max(0, scrollContainer.scrollLeft - (leftLimit - caretRect.left));
    }
}

function textPositionForOffset(element, offset) {
    const previewPosition = markdownPreviewTextPosition(element, offset);
    if (previewPosition) return previewPosition;
    let remaining = Math.max(0, Number(offset || 0));
    let lastText = null;

    function walk(node) {
        if (node.nodeType === Node.TEXT_NODE) {
            lastText = node;
            const length = node.textContent.length;
            if (remaining <= length) {
                return { node, offset: remaining };
            }
            remaining -= length;
            return null;
        }

        for (const child of node.childNodes) {
            const found = walk(child);
            if (found) return found;
        }
        return null;
    }

    return walk(element) || {
        node: lastText || element,
        offset: lastText ? lastText.textContent.length : element.childNodes.length
    };
}

function caretRectForOffset(element, offset, visualY = null) {
    if (!element) return null;
    const textLength = lineTextFromElement(element).length;
    if (textLength === 0) {
        const rect = element.getBoundingClientRect();
        const styles = window.getComputedStyle(element);
        const paddingLeft = Number.parseFloat(styles.paddingLeft) || 0;
        const parsedLineHeight = Number.parseFloat(styles.lineHeight);
        const height = Math.max(1, Number.isFinite(parsedLineHeight) ? parsedLineHeight : viewportController.lineHeight);
        const top = rect.top + Math.max(0, (rect.height - height) / 2);
        const left = rect.left + paddingLeft;
        return { left, right: left, top, bottom: top + height, height };
    }

    const position = textPositionForOffset(element, offset);
    if (!position?.node) return null;

    const range = document.createRange();
    try {
        range.setStart(position.node, position.offset);
        range.collapse(true);
        const maxCaretHeight = Math.max(viewportController.lineHeight * 1.75, viewportController.lineHeight + 8);
        // At a soft wrap a collapsed range has two rectangles. Its bounding
        // box spans both rows and the full text width, so it is not a caret.
        const caretRects = Array.from(range.getClientRects());
        // Highlighted tokens may put the downstream side in another text node,
        // so the range at the preceding token's end only reports the upstream side.
        if (position.node.nodeType === Node.TEXT_NODE &&
            position.offset === position.node.textContent.length && offset < textLength) {
            const next = textPositionForOffset(element, offset + 1);
            if (next.node !== position.node && next.offset > 0) {
                range.setStart(next.node, next.offset - 1);
                range.collapse(true);
                caretRects.push(...range.getClientRects());
            }
        }
        const rects = caretRects.filter(rect =>
            rect.height > 0 && rect.height <= maxCaretHeight);
        if (rects.length > 0) {
            let index = hasUpstreamCaretAffinity(element, offset) ? 0 : rects.length - 1;
            if (Number.isFinite(visualY)) {
                index = rects.reduce((best, rect, candidate) =>
                    Math.abs(rect.top + rect.height / 2 - visualY) <
                    Math.abs(rects[best].top + rects[best].height / 2 - visualY) ? candidate : best, 0);
            }
            const rect = rects[index];
            return {
                left: rect.left, right: rect.right, top: rect.top,
                bottom: rect.bottom, height: rect.height,
                affinity: rect.top + rect.height / 2 < rects[rects.length - 1].top ? 'upstream' : 'downstream'
            };
        }
        let rect = range.getBoundingClientRect();
        if (rect && (rect.width > 0 || rect.height > 0) && rect.height <= maxCaretHeight) return rect;

        if (offset > 0) {
            const before = textPositionForOffset(element, offset - 1);
            range.setStart(before.node, before.offset);
            range.setEnd(position.node, position.offset);
            rect = range.getBoundingClientRect();
            if (rect && (rect.width > 0 || rect.height > 0)) {
                return { left: rect.right, right: rect.right, top: rect.top, bottom: rect.bottom, height: rect.height || viewportController.lineHeight };
            }
        }
        if (offset < textLength) {
            const after = textPositionForOffset(element, offset + 1);
            range.setStart(position.node, position.offset);
            range.setEnd(after.node, after.offset);
            rect = range.getBoundingClientRect();
            if (rect && (rect.width > 0 || rect.height > 0)) {
                return { left: rect.left, right: rect.left, top: rect.top, bottom: rect.bottom, height: rect.height || viewportController.lineHeight };
            }
        }
    } catch {
        return null;
    } finally {
        range.detach?.();
    }

    return null;
}

function nativeOffsetFromPointInElement(element, clientX, clientY) {
    let range = null;
    if (document.caretRangeFromPoint) {
        range = document.caretRangeFromPoint(clientX, clientY);
    } else if (document.caretPositionFromPoint) {
        const position = document.caretPositionFromPoint(clientX, clientY);
        if (position) {
            range = document.createRange();
            range.setStart(position.offsetNode, position.offset);
        }
    }

    if (!range || !element.contains(range.startContainer)) {
        return null;
    }

    const before = range.cloneRange();
    before.selectNodeContents(element);
    before.setEnd(range.startContainer, range.startOffset);
    return before.toString().length;
}

function isRectOnAdjacentVisualLine(referenceRect, candidateRect, direction, lineStep) {
    if (!referenceRect || !candidateRect || !direction) return true;

    const referenceCenter = referenceRect.top + (referenceRect.height || lineStep) / 2;
    const candidateCenter = candidateRect.top + (candidateRect.height || lineStep) / 2;
    const tolerance = Math.max(3, lineStep * 0.4);
    return direction < 0
        ? candidateCenter < referenceCenter - tolerance
        : candidateCenter > referenceCenter + tolerance;
}

function offsetFromPointInElement(element, clientX, clientY, referenceRect = null, direction = 0, lineStep = viewportController.lineHeight) {
    const isOnTargetRow = rect => rect &&
        Math.abs(rect.top + rect.height / 2 - clientY) <= lineStep / 2 &&
        isRectOnAdjacentVisualLine(referenceRect, rect, direction, lineStep);
    const nativeOffset = nativeOffsetFromPointInElement(element, clientX, clientY);
    if (nativeOffset !== null) {
        const nativeRect = caretRectForOffset(element, nativeOffset, clientY);
        if (isOnTargetRow(nativeRect)) {
            return nativeOffset;
        }
    }

    const textLength = lineTextFromElement(element).length;
    let bestOffset = null;
    let bestDistance = Infinity;
    for (let offset = 0; offset <= textLength; offset++) {
        const rect = caretRectForOffset(element, offset, clientY);
        if (!isOnTargetRow(rect)) continue;
        const x = rect.left;
        const y = rect.top + (rect.height || viewportController.lineHeight) / 2;
        const dx = x - clientX;
        const dy = y - clientY;
        const distance = (dy * dy * 8) + (dx * dx);
        if (distance < bestDistance) {
            bestDistance = distance;
            bestOffset = offset;
        }
    }
    return bestOffset;
}

let _focusRetryTimer = 0;

function updateFullDocumentEditingRow(previousLine, nextLine) {
    if (!usesFullDocumentRender()) return false;

    if (previousLine) {
        viewport.querySelector(`.line-row[data-line="${previousLine}"]`)?.classList.remove('editing-row');
    }

    const targetRow = viewport.querySelector(`.line-row[data-line="${nextLine}"]`);
    if (!targetRow) return false;

    targetRow.classList.add('editing-row');
    return true;
}

function focusLine(lineNumber, columnZeroBased = 0, scrollMargin = 0, affinity = null) {
    // Explicit navigation (including search and go-to-line) reveals the target.
    // Selection of folded text keeps focus on its visible header instead.
    revealFoldedLine(lineNumber);
    if (_focusRetryTimer) {
        clearTimeout(_focusRetryTimer);
        _focusRetryTimer = 0;
    }
    const previousEditingLine = state.editingLine;
    state.editingLine = Math.min(Math.max(1, Number(lineNumber || 1)), state.lineCount);
    const fullDocumentEditingRowPatched = updateFullDocumentEditingRow(
        previousEditingLine,
        state.editingLine);
    if (state.inlineLivePreviewEnabled && state.inlineLivePreviewSourceLine) {
        state.inlineLivePreviewSourceLine = state.editingLine;
        const targetLine = state.editingLine;
        const targetColumn = Math.max(0, Number(columnZeroBased || 0));
        const targetElement = viewport.querySelector(`.line-text[data-line="${targetLine}"]`);
        // Blank runs share one editable host. Its source line must be rebound
        // when navigation targets another blank in that same rendered run.
        queueRender(!usesMarkdownPreviewEditing(state) || targetElement?.getAttribute('contenteditable') !== 'true');
        requestAnimationFrame(() => {
            const element = viewport.querySelector(`.line-text[data-line="${targetLine}"]`);
            if (element && element.getAttribute('contenteditable') === 'true') {
                setCaret(element, targetColumn, 0, true, true, affinity);
                keepElementInView(element, targetColumn, scrollMargin);
            }
        });
        return;
    }
    const wrappedTargetTop = lineTop(lineNumber);

    if (usesCompressedScroll()) {
        const metrics = compressedScrollMetrics();
        const firstVisible = foldingController.visibleIndex(lineAt(scrollContainer.scrollTop));
        const targetIndex = foldingController.visibleIndex(lineNumber);
        const lastVisible = Math.min(metrics.maxFirstLine, firstVisible + metrics.visibleRows - 1);
        const marginRows = Math.max(0, Math.ceil(scrollMargin / viewportController.lineHeight));
        const isFarAway = targetIndex < firstVisible - metrics.visibleRows ||
            targetIndex > lastVisible + metrics.visibleRows;
        let nextFirstVisible = firstVisible;

        if (isFarAway) {
            nextFirstVisible = targetIndex - Math.floor(metrics.visibleRows / 2);
        } else if (targetIndex <= firstVisible + marginRows) {
            nextFirstVisible = targetIndex - marginRows;
        } else if (targetIndex >= lastVisible - marginRows) {
            nextFirstVisible = targetIndex - metrics.visibleRows + marginRows + 1;
        }

        nextFirstVisible = Math.min(metrics.maxFirstLine, Math.max(1, nextFirstVisible));
        if (nextFirstVisible !== firstVisible) {
            scrollContainer.scrollTop = lineTop(foldingController.lineAtVisibleIndex(nextFirstVisible, state.lineCount));
        }
    } else if (scrollMargin > 0) {
        const viewTop = scrollContainer.scrollTop;
        const viewBottom = viewTop + scrollContainer.clientHeight;
        const lineH = lineHeightFor(lineNumber);
        const targetBottom = wrappedTargetTop + lineH;

        let caretTop = null;
        let caretBottom = null;
        const existingEl = viewport.querySelector(`.line-text[data-line="${lineNumber}"]`);
        if (existingEl && existingEl.getAttribute('contenteditable') === 'true') {
            const cr = caretRectForOffset(existingEl, columnZeroBased);
            if (cr) {
                const containerRect = scrollContainer.getBoundingClientRect();
                caretTop = cr.top - containerRect.top + viewTop;
                caretBottom = cr.bottom - containerRect.top + viewTop;
            }
        }

        const checkTop = caretTop !== null ? caretTop : wrappedTargetTop;
        const checkBottom = caretBottom !== null ? caretBottom : targetBottom;

        if (checkBottom >= viewBottom - scrollMargin) {
            const maxScroll = Math.max(0, scrollContainer.scrollHeight - scrollContainer.clientHeight);
            scrollContainer.scrollTop = Math.min(maxScroll, scrollContainer.scrollTop + (checkBottom - (viewBottom - scrollMargin)));
        } else if (checkTop <= viewTop + scrollMargin) {
            scrollContainer.scrollTop = Math.max(0, scrollContainer.scrollTop - ((viewTop + scrollMargin) - checkTop));
        }
    } else {
        const lineH = lineHeightFor(lineNumber);
        if (wrappedTargetTop < scrollContainer.scrollTop ||
            wrappedTargetTop > scrollContainer.scrollTop + scrollContainer.clientHeight - lineH) {
            const isFarAway = Math.abs(wrappedTargetTop - (scrollContainer.scrollTop + scrollContainer.clientHeight / 2)) > scrollContainer.clientHeight;
            if (isFarAway) {
                scrollContainer.scrollTop = Math.max(0, wrappedTargetTop - Math.floor(scrollContainer.clientHeight / 2));
            } else {
                if (wrappedTargetTop < scrollContainer.scrollTop) {
                    scrollContainer.scrollTop = wrappedTargetTop;
                } else {
                    const maxScroll = Math.max(0, scrollContainer.scrollHeight - scrollContainer.clientHeight);
                    scrollContainer.scrollTop = Math.min(maxScroll, wrappedTargetTop - scrollContainer.clientHeight + lineH);
                }
            }
        }
    }

    if (!fullDocumentEditingRowPatched) {
        queueRender(true);
    }
    let retries = 10;
    function tryFocus() {
        const element = viewport.querySelector(`.line-text[data-line="${lineNumber}"]`);
        if (element && element.getAttribute('contenteditable') === 'true') {
            setCaret(element, columnZeroBased, 0, true, true, affinity);
            _focusRetryTimer = 0;
        } else if (retries > 0) {
            retries--;
            _focusRetryTimer = setTimeout(tryFocus, 20);
        }
    }

    // If the target row is already rendered, move the DOM caret in the same
    // key event.  Delaying even one macrotask lets held Enter keydown events
    // hit the old focused row and split the wrong line.
    tryFocus();
}

function keepElementInView(element, offset = getCaretOffset(element), bottomMargin = 0) {
    const containerRect = scrollContainer.getBoundingClientRect();
    const rect = caretRectForOffset(element, offset);
    if (!rect || rect.height <= 0 || scrollContainer.clientHeight <= 0) return;
    const bottomLimit = containerRect.bottom - Math.min(bottomMargin,
        Math.max(0, scrollContainer.clientHeight - rect.height));
    const maxScroll = Math.max(0, scrollContainer.scrollHeight - scrollContainer.clientHeight);
    if (rect.top < containerRect.top) {
        scrollContainer.scrollTop = Math.max(0, scrollContainer.scrollTop - visualScrollDeltaToScrollTopDelta(containerRect.top - rect.top));
    } else if (rect.bottom > bottomLimit) {
        scrollContainer.scrollTop = Math.min(maxScroll,
            scrollContainer.scrollTop + visualScrollDeltaToScrollTopDelta(rect.bottom - bottomLimit));
    }
}

function capturePreviewInputScrollAnchor(element) {
    previewInputScrollAnchor = null;
    if (!usesMarkdownPreviewEditing(state) || element?.getAttribute('contenteditable') !== 'true' ||
        element.dataset.markdownPreviewLine === 'table') return;
    const rect = caretRectForOffset(element, getCaretOffset(element));
    const containerRect = scrollContainer.getBoundingClientRect();
    if (!rect || rect.height <= 0 || rect.top < containerRect.top || rect.bottom > containerRect.bottom) return;
    previewInputScrollAnchor = {
        element, documentId: state.hostDocumentId, width: scrollContainer.clientWidth,
        top: scrollContainer.scrollTop, caretRowTop: rect.top - element.getBoundingClientRect().top,
        caretViewportTop: rect.top - containerRect.top
    };
}

function requestInputCaretReveal(element, offset) {
    if (!state.inlineLivePreviewEnabled || element?.dataset.markdownPreviewLine === 'table') return;
    if (state.editScrollRestore === previewInputScrollRestore) state.editScrollRestore = null;
    previewInputScrollRestore = null;
    let scroll = null;
    const anchor = previewInputScrollAnchor;
    if (anchor?.element === element && anchor.documentId === state.hostDocumentId &&
        anchor.width === scrollContainer.clientWidth && usesMarkdownPreviewEditing(state)) {
        const rect = caretRectForOffset(element, offset);
        // Compare within the edited line: remeasuring a block above moves both
        // its element and caret, but does not mean the caret wrapped to a new row.
        const rowDelta = rect ? rect.top - element.getBoundingClientRect().top - anchor.caretRowTop : Infinity;
        const nextViewportTop = anchor.caretViewportTop + rowDelta;
        const movedUpWithinView = rowDelta < 0 && nextViewportTop >= 0 &&
            nextViewportTop + (rect?.height || 0) <= scrollContainer.clientHeight;
        // Deleting across a soft wrap moves the caret upward. Applying the
        // typing bottom guard here would scroll down while Backspace moves up.
        if (Math.abs(rowDelta) <= 1 || movedUpWithinView) {
            scroll = { top: anchor.top, left: scrollContainer.scrollLeft };
            previewInputScrollRestore = scroll;
            state.editScrollRestore = scroll;
            scrollContainer.scrollTop = scroll.top;
        }
    }
    pendingInputCaretReveal = { line: Number(element.dataset.line), column: offset, scroll };
    // Structural edits paint before this frame. Ordinary native/IME input can
    // reveal its caret without moving focus, selection, or the composing node.
    requestAnimationFrame(revealPendingInputCaret);
}

function revealPendingInputCaret() {
    const pending = pendingInputCaretReveal;
    if (!pending) return;
    pendingInputCaretReveal = null;
    const element = document.activeElement?.closest?.('.line-text');
    if (!element || Number(element.dataset.line) !== pending.line ||
        getCaretOffset(element) !== pending.column) return;
    if (pending.scroll) {
        scrollContainer.scrollTop = pending.scroll.top;
        return;
    }
    keepElementInView(element, pending.column, 3 * viewportController.lineHeight);
}

function textPositionForOffsetInElement(element, offset) {
    if (!element) return null;

    let remaining = Math.max(0, Number(offset || 0));
    let lastTextNode = null;

    function walk(node) {
        if (node.nodeType === Node.TEXT_NODE) {
            lastTextNode = node;
            const length = node.textContent.length;
            if (remaining <= length) {
                return { node, offset: remaining };
            }
            remaining -= length;
            return null;
        }

        for (const child of node.childNodes) {
            const found = walk(child);
            if (found) return found;
        }
        return null;
    }

    return walk(element) || (lastTextNode
        ? { node: lastTextNode, offset: lastTextNode.textContent.length }
        : null);
}

function setNativeSelectionRangeInElement(element, startOffset, endOffset) {
    if (!element || element.getAttribute?.('contenteditable') !== 'true') return false;

    const textLength = lineTextFromElement(element).length;
    const start = Math.max(0, Math.min(Number(startOffset || 0), textLength));
    const end = Math.max(start, Math.min(Number(endOffset || 0), textLength));
    const startPosition = markdownPreviewTextPosition(element, start, 1) || textPositionForOffsetInElement(element, start);
    const endPosition = markdownPreviewTextPosition(element, end, -1) || textPositionForOffsetInElement(element, end);
    if (!startPosition || !endPosition) return false;

    const range = document.createRange();
    range.setStart(startPosition.node, startPosition.offset);
    range.setEnd(endPosition.node, endPosition.offset);

    const contentEditor = (startPosition.node.nodeType === Node.ELEMENT_NODE ? startPosition.node : startPosition.node.parentElement)?.closest('.md-preview-content[contenteditable="true"]');
    (contentEditor || element).focus({ preventScroll: true });
    const domSelection = window.getSelection();
    if (!domSelection) return false;
    domSelection.removeAllRanges();
    domSelection.addRange(range);
    return true;
}

export {
    caretRectForOffset,
    capturePreviewInputScrollAnchor,
    requestInputCaretReveal,
    revealPendingInputCaret,
    compositionSelectionRange,
    focusLine,
    getCaretOffset,
    inputRangeInElement,
    isPointOnScrollContainerScrollbar,
    keepElementInView,
    lineElementFromEvent,
    lineTextFromElement,
    makeEditablePlainText,
    offsetFromPointInElement,
    positionFromPointer,
    selectWordAtPointer,
    setCaret,
    setNativeSelectionRangeInElement
};
