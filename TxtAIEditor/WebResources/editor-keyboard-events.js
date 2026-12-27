import {
    scrollContainer,
    viewport
} from './editor-dom.js';
import {
    activeEditableElement,
    containsHangulInputText,
    csvTableMode,
    dragDropController,
    hexEditorMode,
    imeController,
    isHangulImeKeyEvent,
    isPlainTextKey,
    lineTop,
    post,
    queueColumnTextInputFallback,
    queueRender,
    reportCursorAndSelection,
    selectionController,
    state,
    syncCustomSelectionClass,
    usesCompressedScroll,
    visualScrollDeltaToScrollTopDelta,
    viewportController
} from './editor-core.js';
import {
    activeColumnSelection,
    hasCustomSelection,
    normalizeSelection
} from './editor-selection.js';
import {
    applyMarkdownCommand,
    changeLineIndent,
    commitLine,
    compositionSelectionRange,
    focusLine,
    getCaretOffset,
    copySelectionToClipboard,
    cutSelectionToClipboard,
    insertPlainTextByModel,
    isModelRepeatKey,
    lineElementFromEvent,
    lineTextFromElement,
    markNativeBeforeInputHandled,
    moveCaretHorizontal,
    moveCaretVertical,
    moveCaretWord,
    moveSelectedLines,
    normalizedModelRepeatKey,
    pasteFromClipboard,
    prepareMultilineCompositionHost,
    queueLineAction,
    releaseModelRepeatKey,
    resetModelRepeatState,
    runBackspaceRepeatFromHost,
    scheduleModelRepeatEdit,
    selectAll,
    submitHexEdit,
    splitCurrentLine,
    undoRedo
} from './editor-commands.js';
import {
    autocompleteState,
    cancelAutocompleteCaretRestore,
    hideAutocomplete,
    insertSelectedCandidate,
    moveAutocompleteActiveIndex,
    triggerAutocomplete
} from './editor-autocomplete.js';
import { cancelPostEditFocusFollowUps } from './editor-edit-focus.js';
import { keepElementInView } from './editor-caret.js';
import { usesMarkdownPreviewEditing } from './editor-markdown-preview-edit.js';
import { isBackspaceKey, MODEL_REPEAT_INTERVAL_MS } from './editor-repeat-input.js';

const BACKSPACE_FALLBACK_DELAY_MS = 400;
const IME_BACKSPACE_TAP_WINDOW_MS = 150;
const IME_BACKSPACE_REPLY_TIMEOUT_MS = 160;

export function bindKeyboardEvents({ openFindPanel, cancelDragInteraction }) {
    let imeBackspaceHeld = false;
    let imeBackspaceProbe = null;
    let backspaceRequestId = 0;

    function canProbeImeBackspace(probe) {
        const active = document.activeElement;
        return !document.hidden && document.hasFocus() &&
            !state.readOnly && !csvTableMode.isEnabled && state.language !== 'hex' &&
            probe.documentId === state.hostDocumentId && probe.viewId === state.viewId &&
            (active?.id === 'ime-bypass-textarea' ||
                active?.matches?.('.line-text[contenteditable="true"]'));
    }

    function stopImeBackspaceProbe() {
        const probe = imeBackspaceProbe;
        if (!probe) return;
        imeBackspaceProbe = null;
        clearTimeout(probe.timer);
        if (probe.repeating) releaseModelRepeatKey('Backspace');
    }

    function requestImeBackspaceState(probe) {
        if (imeBackspaceProbe !== probe) return;
        if (!canProbeImeBackspace(probe)) {
            stopImeBackspaceProbe();
            return;
        }

        probe.requestId = ++backspaceRequestId;
        probe.requestedAt = performance.now();
        probe.timer = setTimeout(() => {
            if (imeBackspaceProbe === probe) stopImeBackspaceProbe();
        }, IME_BACKSPACE_REPLY_TIMEOUT_MS);
        post({ type: 'requestBackspaceKeyState', requestId: probe.requestId });
    }

    function startImeBackspaceProbe(repeatDelayMs = BACKSPACE_FALLBACK_DELAY_MS) {
        const repeatAt = performance.now() + repeatDelayMs;
        if (imeBackspaceProbe) {
            imeBackspaceProbe.repeatAt = Math.min(imeBackspaceProbe.repeatAt, repeatAt);
            return;
        }
        if (!window.chrome?.webview || !state.hostDocumentId) return;

        // The IME can consume the Backspace that ends composition and leave no
        // usable DOM repeat. Confirm the physical key through the editor host.
        imeBackspaceProbe = {
            documentId: state.hostDocumentId,
            viewId: state.viewId,
            repeatAt,
            repeating: false,
            requestId: 0,
            requestedAt: 0,
            timer: 0
        };
        requestImeBackspaceState(imeBackspaceProbe);
    }

    function handleBackspaceKeyState({ requestId, isDown }) {
        const probe = imeBackspaceProbe;
        if (!probe || requestId !== probe.requestId) return;
        clearTimeout(probe.timer);
        probe.requestId = 0;

        if (!isDown || !canProbeImeBackspace(probe)) {
            stopImeBackspaceProbe();
            if (!isDown) {
                imeBackspaceHeld = false;
                releaseModelRepeatKey('Backspace');
            }
            return;
        }

        // Include the host round trip in the repeat interval. Recheck promptly
        // when a reply lands just before the next edit is due.
        const now = performance.now();
        let delay = Math.max(0, probe.requestedAt + MODEL_REPEAT_INTERVAL_MS - now);
        if (now < probe.repeatAt) {
            delay = Math.min(delay, probe.repeatAt - now);
        } else if (!imeController.isComposing) {
            const nextEditDelay = runBackspaceRepeatFromHost();
            if (nextEditDelay === null) {
                stopImeBackspaceProbe();
                return;
            }
            probe.repeating = true;
            delay = Math.min(delay, nextEditDelay);
        }
        probe.timer = setTimeout(() => requestImeBackspaceState(probe), delay);
    }

    function samePosition(a, b) {
        return !!a && !!b && a.line === b.line && a.column === b.column;
    }

    function selectionFocusPosition(fallbackPosition) {
        if (!selectionController.selection || !selectionController.anchor) return fallbackPosition;

        if (samePosition(selectionController.selection.start, selectionController.anchor) &&
            !samePosition(selectionController.selection.end, selectionController.anchor)) {
            return selectionController.selection.end;
        }

        if (samePosition(selectionController.selection.end, selectionController.anchor) &&
            !samePosition(selectionController.selection.start, selectionController.anchor)) {
            return selectionController.selection.start;
        }

        return fallbackPosition;
    }

    function extendSelectionToLineBoundary(element, moveToEnd) {
        const fallbackPosition = {
            line: Number(state.currentLine || element.dataset.line || 1),
            column: Math.max(0, Number(state.currentColumn || 1) - 1)
        };
        const focus = selectionFocusPosition(fallbackPosition);
        const targetLine = Math.min(state.lineCount, Math.max(1, Number(focus.line || 1)));
        const targetElement = Number(element.dataset.line || 0) === targetLine
            ? element
            : viewport.querySelector(`.line-text[data-line="${targetLine}"]`);
        const targetText = targetElement
            ? (targetElement.textContent || '').replace(/\u00a0/g, ' ')
            : (state.cache.get(targetLine) || '');
        const targetColumn = moveToEnd ? targetText.length : 0;
        const target = { line: targetLine, column: targetColumn };
        const anchor = selectionController.anchor || focus;

        selectionController.anchor = anchor;
        selectionController.selection = samePosition(anchor, target)
            ? null
            : { start: anchor, end: target };
        state.currentLine = targetLine;
        state.currentColumn = targetColumn + 1;
        syncCustomSelectionClass();
        queueRender(true);
        setTimeout(() => focusLine(targetLine, targetColumn, 3 * viewportController.lineHeight), 0);
        reportCursorAndSelection();
    }

    function focusOrSelectHome(extendSelection) {
        const targetLine = 1;
        const targetColumn = 0;

        const element = activeEditableElement();
        const lineNumber = element ? Number(element.dataset.line || state.currentLine || 1) : state.currentLine;
        const caret = element ? getCaretOffset(element) : (state.currentColumn - 1);

        if (extendSelection) {
            const anchor = selectionController.anchor || { line: lineNumber, column: caret };
            selectionController.anchor = anchor;
            selectionController.selection = (anchor.line === targetLine && anchor.column === targetColumn)
                ? null
                : { start: anchor, end: { line: targetLine, column: targetColumn } };
            state.currentLine = targetLine;
            state.currentColumn = targetColumn + 1;
            syncCustomSelectionClass();
            queueRender(true);
            setTimeout(() => focusLine(targetLine, targetColumn), 0);
            reportCursorAndSelection();
        } else {
            selectionController.selection = null;
            selectionController.anchor = { line: targetLine, column: targetColumn };
            state.currentLine = targetLine;
            state.currentColumn = targetColumn + 1;
            syncCustomSelectionClass();
            focusLine(targetLine, targetColumn);
            reportCursorAndSelection();
        }
    }

    function cancelPendingEnd() {
        if (state.pendingLineActions.length) {
            state.pendingLineActions = state.pendingLineActions.filter(action => action.kind !== 'documentEnd');
        }
    }

    document.addEventListener('pointerdown', cancelPendingEnd, true);
    document.addEventListener('wheel', cancelPendingEnd, { capture: true, passive: true });
    document.addEventListener('compositionstart', cancelPendingEnd, true);

    function focusOrSelectEnd(extendSelection) {
        const targetLine = state.lineCount;
        const documentId = state.hostDocumentId;
        // Capture the anchor before scrolling recycles the current editable row.
        const element = activeEditableElement();
        const anchor = selectionController.anchor || {
            line: element ? Number(element.dataset.line) : state.currentLine,
            column: element ? getCaretOffset(element) : state.currentColumn - 1
        };

        function proceed() {
            if (documentId !== state.hostDocumentId || imeController.isComposing) return;
            const targetColumn = state.cache.get(targetLine).length;
            const end = { line: targetLine, column: targetColumn };
            selectionController.anchor = extendSelection ? anchor : end;
            selectionController.selection = extendSelection &&
                (anchor.line !== targetLine || anchor.column !== targetColumn) ? { start: anchor, end } : null;
            state.currentLine = targetLine;
            state.currentColumn = targetColumn + 1;
            syncCustomSelectionClass();
            if (extendSelection) queueRender(true);
            focusLine(targetLine, targetColumn);
            // The old DOM selection can still be active until the virtual rows render.
            reportCursorAndSelection(null);
            requestAnimationFrame(() => {
                if (imeController.isComposing || documentId !== state.hostDocumentId ||
                    state.currentLine !== targetLine || state.currentColumn !== targetColumn + 1) return;
                const row = viewport.querySelector(`.line-text[data-line="${targetLine}"]`);
                if (row) keepElementInView(row, targetColumn);
            });
        }

        if (state.cache.has(targetLine)) {
            proceed();
        } else {
            const halfPage = Math.floor(scrollContainer.clientHeight / 2);
            scrollContainer.scrollTop = usesCompressedScroll()
                ? lineTop(targetLine)
                : Math.max(0, lineTop(targetLine) - halfPage);
            queueLineAction({ kind: 'documentEnd', lineNumber: targetLine, proceed });
            queueRender(true);
        }
    }

    // 초기 대기 시간을 300ms로 설정하여 살짝 누른 단일 키에서 반복이 시작되지 않도록 한다.
    // Windows 기본 키 반복 지연(~250–500ms)과 비슷한 값으로, 의도적인 길게 누름만 반복시킨다.
    const KEYBOARD_VERTICAL_REPEAT_INITIAL_DELAY_MS = 300;
    // 반복 간격을 50ms(초당 약 20줄)로 설정하여 반복 중에도 줄 단위 이동을 제어하기 쉽게 한다.
    // 이전 값 32ms는 너무 빨라서 반복이 시작되면 2–3줄이 순식간에 이동했다.
    const KEYBOARD_VERTICAL_REPEAT_INTERVAL_MS = 50;
    let keyboardVerticalRepeat = {
        key: '',
        direction: 0,
        extendSelection: false,
        timer: 0
    };
    let autocompleteNavigationKey = '';
    let autocompleteNavigationAt = 0;

    function isDuplicateAutocompleteNavigationKey(event) {
        if (event.repeat) return false;

        const key = event.key || '';
        const now = performance.now();
        const isDuplicate = autocompleteNavigationKey === key && now - autocompleteNavigationAt < 80;
        autocompleteNavigationKey = key;
        autocompleteNavigationAt = now;
        return isDuplicate;
    }

    function clearAutocompleteNavigationKey(key = '') {
        if (!key || key === autocompleteNavigationKey) {
            autocompleteNavigationKey = '';
            autocompleteNavigationAt = 0;
        }
    }

    function handleUndoRedoShortcut(event, name) {
        event.preventDefault();
        event.stopImmediatePropagation();
        hideAutocomplete(700);

        undoRedo(name);
    }

    function clearKeyboardVerticalRepeatTimer() {
        if (keyboardVerticalRepeat.timer) {
            clearTimeout(keyboardVerticalRepeat.timer);
            keyboardVerticalRepeat.timer = 0;
        }
    }

    function stopKeyboardVerticalRepeat(key = '') {
        if (key && keyboardVerticalRepeat.key && keyboardVerticalRepeat.key !== key) return;
        clearKeyboardVerticalRepeatTimer();
        keyboardVerticalRepeat = {
            key: '',
            direction: 0,
            extendSelection: false,
            timer: 0
        };
    }

    function scrollEditorVertically(direction) {
        const visualDelta = direction * Math.max(1, Number(viewportController.lineHeight || 1));
        const scrollDelta = usesCompressedScroll()
            ? visualScrollDeltaToScrollTopDelta(visualDelta)
            : visualDelta;
        const maximumScrollTop = Math.max(0, scrollContainer.scrollHeight - scrollContainer.clientHeight);
        scrollContainer.scrollTop = Math.min(
            maximumScrollTop,
            Math.max(0, scrollContainer.scrollTop + scrollDelta));
    }

    function editableElementForKeyboardVerticalRepeat() {
        const currentLineElement = viewport.querySelector(`.line-text[data-line="${state.currentLine}"]`);
        if (currentLineElement && currentLineElement.getAttribute('contenteditable') === 'true') {
            return currentLineElement;
        }

        const active = activeEditableElement();
        if (active && active.getAttribute('contenteditable') === 'true' &&
            Number(active.dataset.line || 0) === state.currentLine) {
            return active;
        }

        return null;
    }

    function scheduleKeyboardVerticalRepeat(delayMs) {
        clearKeyboardVerticalRepeatTimer();
        if (!keyboardVerticalRepeat.key) return;

        keyboardVerticalRepeat.timer = setTimeout(() => {
            keyboardVerticalRepeat.timer = 0;
            if (!keyboardVerticalRepeat.key) return;

            const repeatElement = editableElementForKeyboardVerticalRepeat();
            if (repeatElement) {
                moveCaretVertical(
                    repeatElement,
                    keyboardVerticalRepeat.direction,
                    keyboardVerticalRepeat.extendSelection);
            }

            scheduleKeyboardVerticalRepeat(KEYBOARD_VERTICAL_REPEAT_INTERVAL_MS);
        }, delayMs);
    }

    function startKeyboardVerticalRepeat(event, element, direction) {
        event.preventDefault();

        const key = event.key;
        const extendSelection = !!event.shiftKey;
        const isSameRepeat = keyboardVerticalRepeat.key === key && keyboardVerticalRepeat.direction === direction;

        keyboardVerticalRepeat.key = key;
        keyboardVerticalRepeat.direction = direction;
        keyboardVerticalRepeat.extendSelection = extendSelection;

        // OS/browser key repeat can queue many keydown events while rendering/focusing is busy.
        // Drive vertical navigation from one cancellable timer instead so release stops immediately.
        if (event.repeat && isSameRepeat) {
            return true;
        }

        clearKeyboardVerticalRepeatTimer();
        moveCaretVertical(element, direction, extendSelection);
        scheduleKeyboardVerticalRepeat(KEYBOARD_VERTICAL_REPEAT_INITIAL_DELAY_MS);
        return true;
    }

    document.addEventListener('keydown', event => {
        cancelPendingEnd();
        const backspace = isBackspaceKey(event);
        const unidentifiedImeKey = (!event.code || event.code === 'Unidentified') &&
            (event.key === 'Process' || event.keyCode === 229);
        if (!backspace && !unidentifiedImeKey) {
            stopImeBackspaceProbe();
        }

        // A delayed caret restore from an accepted completion must never move the
        // caret after the user has started the next physical key or IME input.
        cancelAutocompleteCaretRestore();
        cancelPostEditFocusFollowUps();
        const earlyCtrl = event.ctrlKey || event.metaKey;
        const earlyKey = event.key ? event.key.toLowerCase() : '';
        if (earlyCtrl && earlyKey === 's') {
            event.preventDefault();
            hideAutocomplete(300);
            post({ type: 'shortcut', name: event.shiftKey ? 'saveAs' : 'save' });
            return;
        }

        const activeTarget = event.target;
        const isNativeHexInputTarget = activeTarget && (
            activeTarget.closest?.('#find-panel') ||
            activeTarget.tagName === 'INPUT' ||
            activeTarget.tagName === 'TEXTAREA'
        );
        if (state.language === 'hex' && hexEditorMode.isEditable && !isNativeHexInputTarget &&
            !earlyCtrl && !event.altKey && handleHexEditorKey(event)) {
            return;
        }

        if (event.key === 'Escape' && dragDropController.isActive) {
            event.preventDefault();
            selectionController.isSelecting = false;
            cancelDragInteraction();
            queueRender(true);
            return;
        }

        const listTabElement = event.key === 'Tab' && !isNativeHexInputTarget
            ? lineElementFromEvent(event) || document.activeElement?.closest?.('.line-text') : null;
        const markdownListTab = listTabElement && state.inlineLivePreviewEnabled && !earlyCtrl && !event.altKey &&
            !imeController.isComposing && !isHangulImeKeyEvent(event) &&
            !(autocompleteState.isOpen && state.autocompleteOnTab) &&
            (['markdown', 'md'].includes(state.language) || usesMarkdownPreviewEditing(state)) &&
            !['code', 'code-empty'].includes(listTabElement.dataset.markdownPreviewLine) &&
            !listTabElement.closest('.live-preview-source-code, .live-preview-source-math') &&
            /^[ \t]*(?:[-*+]|\d+[.)])[ \t]+/.test(state.cache.get(Number(listTabElement.dataset.line)) || '');
        if (markdownListTab) {
            event.preventDefault();
            hideAutocomplete();
            commitLine(listTabElement);
            changeLineIndent(event.shiftKey ? -1 : 1);
            return;
        }

        if (autocompleteState.isOpen) {
            if (event.key === 'ArrowLeft' || event.key === 'ArrowRight' ||
                backspace || event.key === 'Delete') {
                hideAutocomplete();
            }
            if ((event.key === ' ' || event.code === 'Space') && !event.ctrlKey && !event.metaKey && !event.altKey) {
                hideAutocomplete(300);
            }
            if (event.key === 'ArrowDown' && !earlyCtrl && !event.altKey) {
                event.preventDefault();
                event.stopImmediatePropagation();
                if (!isDuplicateAutocompleteNavigationKey(event)) {
                    moveAutocompleteActiveIndex(1);
                }
                return;
            }
            if (event.key === 'ArrowUp' && !earlyCtrl && !event.altKey) {
                event.preventDefault();
                event.stopImmediatePropagation();
                if (!isDuplicateAutocompleteNavigationKey(event)) {
                    moveAutocompleteActiveIndex(-1);
                }
                return;
            }
            if (event.key === 'Enter') {
                if (state.autocompleteOnEnter) {
                    event.preventDefault();
                    event.stopImmediatePropagation();
                    insertSelectedCandidate();
                    return;
                } else {
                    hideAutocomplete(300);
                }
            }
            if (event.key === 'Tab' && state.autocompleteOnTab) {
                event.preventDefault();
                event.stopImmediatePropagation();
                insertSelectedCandidate();
                return;
            }
            // event.code는 IME 상태와 무관하게 물리 키를 반환하므로, 한글 조합 중에도 ESC 감지 가능
            // suppressMs=300: compositionend 후 triggerAutocomplete 재호출로 팝업이 다시 열리는 것 방지
            if (event.key === 'Escape' || event.code === 'Escape') {
                event.preventDefault();
                event.stopImmediatePropagation();
                hideAutocomplete(300);
                return;
            }
        }

        if (backspace && (event.isComposing || imeController.isComposing)) {
            // Let the IME edit the composition and remember the held key so
            // the first repeat after compositionend can continue deleting.
            imeBackspaceHeld = !csvTableMode.isEnabled && !state.readOnly &&
                !event.ctrlKey && !event.metaKey && !event.altKey &&
                (lineElementFromEvent(event)?.getAttribute('contenteditable') === 'true' ||
                    activeTarget?.id === 'ime-bypass-textarea');
            if (imeBackspaceHeld) startImeBackspaceProbe(event.repeat ? 0 : IME_BACKSPACE_TAP_WINDOW_MS);
            return;
        }

        if (!backspace && isHangulImeKeyEvent(event)) {
            const active = document.activeElement;
            const isFindOrInput = active && (
                active.closest?.('#find-panel') ||
                active.tagName === 'INPUT' ||
                active.tagName === 'TEXTAREA'
            );
            const verticalImeArrowKey = event.key === 'ArrowUp' || event.key === 'ArrowDown'
                ? event.key
                : (event.code === 'ArrowUp' || event.code === 'ArrowDown' ? event.code : '');
            if (!isFindOrInput && imeController.isComposing && verticalImeArrowKey) {
                const compositionElement = lineElementFromEvent(event) || activeEditableElement();
                // WebView2 reports the arrow key that commits Korean IME text as
                // an in-composition key (often keyCode 229). Moving immediately
                // would touch the native composition selection, so remember the
                // intent and apply it once compositionend has committed the DOM.
                imeController.pendingVerticalNavigation = {
                    direction: verticalImeArrowKey === 'ArrowUp' ? -1 : 1,
                    extendSelection: !!event.shiftKey,
                    lineNumber: Number(compositionElement?.dataset?.line || imeController.compositionLine || state.currentLine || 1),
                    column: compositionElement ? getCaretOffset(compositionElement) : Math.max(0, state.currentColumn - 1)
                };
            }
            if (!isFindOrInput && !imeController.isComposing && !event.ctrlKey && !event.metaKey && !event.altKey) {
                const imeElement = lineElementFromEvent(event) || activeEditableElement();
                const pendingSelection = compositionSelectionRange();
                if (imeElement && pendingSelection && !pendingSelection.isColumn) {
                    if (pendingSelection.start.line !== pendingSelection.end.line) {
                        // 선택 완료 시 이미 조합 호스트와 caret을 준비했다. 첫 keydown에서는
                        // DOM/focus/Selection을 건드리지 않아 IME가 영문으로 확정되지 않게 한다.
                        state.editingLine = Number(imeElement.dataset.line || state.currentLine || 1);
                    } else {
                        // compositionstart/beforeinput가 실제로 도착한 뒤에만 선택을
                        // 조합용 로컬 편집으로 바꾼다. keyCode 229만으로 문서를 변경하면
                        // 조합이 시작되지 않은 경우 미확정 range edit가 남을 수 있다.
                        state.editingLine = Number(imeElement.dataset.line || state.currentLine || 1);
                    }
                }
            }
            return;
        }

        if (event.key === 'F3') {
            event.preventDefault();
            post({ type: 'shortcut', name: 'f3' });
            return;
        }
        if (event.key === 'F4') {
            event.preventDefault();
            post({ type: 'shortcut', name: 'f4' });
            return;
        }
        if (event.key === 'F7') {
            event.preventDefault();
            event.stopPropagation();
            event.stopImmediatePropagation();
            return;
        }
        if (event.key === 'F9') {
            event.preventDefault();
            post({ type: 'shortcut', name: 'f9' });
            return;
        }
        if (event.key === 'F10') {
            event.preventDefault();
            post({ type: 'shortcut', name: 'f10' });
            return;
        }
        if (event.key === 'F11') {
            event.preventDefault();
            post({ type: 'shortcut', name: 'f11' });
            return;
        }
        if (event.key === 'F12') {
            event.preventDefault();
            post({ type: 'shortcut', name: 'f12' });
            return;
        }

        const ctrl = event.ctrlKey || event.metaKey;
        const key = event.key ? event.key.toLowerCase() : '';

        if (event.altKey && !event.ctrlKey && !event.metaKey && key === 'z') {
            event.preventDefault();
            hideAutocomplete(300);
            post({ type: 'shortcut', name: 'wordWrap' });
            return;
        }

        if (ctrl) {
            const markdownCommand = !event.altKey && !event.shiftKey
                ? ({ b: 'bold', i: 'italic', u: 'underline' })[key]
                : null;
            if (markdownCommand && (!isNativeHexInputTarget || activeTarget.id === 'ime-bypass-textarea') &&
                !csvTableMode.isEnabled && state.language !== 'hex') {
                event.preventDefault();
                event.stopImmediatePropagation();
                if (!state.readOnly && !imeController.isComposing && !event.isComposing && event.keyCode !== 229) {
                    hideAutocomplete(300);
                    if (!event.repeat) applyMarkdownCommand(markdownCommand);
                }
                return;
            }
            if (key === 'c' || key === 'x' || key === 'v') {
                const target = event.target;
                const isNativeInputTarget = target && (
                    target.closest?.('#find-panel') ||
                    target.tagName === 'INPUT' ||
                    target.tagName === 'TEXTAREA'
                );
                if (isNativeInputTarget && target.id !== 'ime-bypass-textarea') {
                    return;
                }

                event.preventDefault();
                if (key === 'c') {
                    copySelectionToClipboard();
                } else if (key === 'x') {
                    cutSelectionToClipboard();
                } else {
                    hideAutocomplete(500);
                    pasteFromClipboard();
                }
                return;
            }
            if (key === '1') {
                event.preventDefault();
                post({ type: 'shortcut', name: 'toggleLeftPanel' });
                return;
            }
            if (key === '2') {
                event.preventDefault();
                post({ type: 'shortcut', name: 'toggleRightPanel' });
                return;
            }
            if (key === '3') {
                event.preventDefault();
                post({ type: 'shortcut', name: 'expandRightPanel' });
                return;
            }
            if (key === '4' && !event.altKey && !event.shiftKey) {
                event.preventDefault();
                if (!event.repeat) post({ type: 'shortcut', name: 'toggleChatTab' });
                return;
            }
            if (key === 'n') {
                event.preventDefault();
                post({ type: 'shortcut', name: 'newTab' });
                return;
            }
            if (key === 's') {
                event.preventDefault();
                hideAutocomplete(300);
                post({ type: 'shortcut', name: event.shiftKey ? 'saveAs' : 'save' });
                return;
            }
            if (key === 'o') {
                event.preventDefault();
                post({ type: 'shortcut', name: 'open' });
                return;
            }
            if (key === 'w') {
                event.preventDefault();
                post({ type: 'shortcut', name: 'closeTab' });
                return;
            }
            if (key === 'p') {
                event.preventDefault();
                post({ type: 'shortcut', name: 'print' });
                return;
            }
            if (key === 'f') {
                event.preventDefault();
                if (event.shiftKey) post({ type: 'shortcut', name: 'searchAll' });
                else openFindPanel();
                return;
            }
            if (event.code === 'Backquote' || event.key === '`' || event.key === '~' || event.key === 'Dead') {
                event.preventDefault();
                post({ type: 'shortcut', name: 'terminal' });
                return;
            }
            if (key === 'a') {
                event.preventDefault();
                if (!event.repeat) selectAll();
                return;
            }
            if (key === 'z') {
                handleUndoRedoShortcut(event, 'undo');
                return;
            }
            if (key === 'y') {
                handleUndoRedoShortcut(event, 'redo');
                return;
            }
        }

        const activeElement = document.activeElement;
        const isEditorImeBypass = activeElement?.id === 'ime-bypass-textarea';
        if (activeElement && !isEditorImeBypass &&
            (activeElement.closest('#find-panel') || activeElement.tagName === 'INPUT' || activeElement.tagName === 'TEXTAREA')) {
            return;
        }

        if (csvTableMode.isEnabled) return;
        // Virtual scrolling may have removed the active row from the DOM.
        if (event.ctrlKey && event.key === 'End') {
            if (event.isComposing || imeController.isComposing || state.readOnly) return;
            if (state.language === 'hex' && !activeEditableElement()) return;
            event.preventDefault();
            focusOrSelectEnd(event.shiftKey);
            return;
        }
        const element = activeEditableElement();
        if (!element || element.getAttribute('contenteditable') !== 'true') return;

        if (event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey &&
            (event.key === 'ArrowUp' || event.key === 'ArrowDown')) {
            event.preventDefault();
            hideAutocomplete(300);
            moveSelectedLines(event.key === 'ArrowUp' ? -1 : 1);
            return;
        }

        if (event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey &&
            (event.key === 'ArrowLeft' || event.key === 'ArrowRight')) {
            event.preventDefault();
            hideAutocomplete(300);
            post({ type: 'shortcut', name: event.key === 'ArrowLeft' ? 'previousTab' : 'nextTab' });
            return;
        }

        if (ctrl && !event.altKey && (event.key === 'ArrowUp' || event.key === 'ArrowDown')) {
            event.preventDefault();
            hideAutocomplete(300);
            scrollEditorVertically(event.key === 'ArrowUp' ? -1 : 1);
            return;
        }

        if (ctrl && !event.altKey && (event.key === 'ArrowLeft' || event.key === 'ArrowRight')) {
            event.preventDefault();
            moveCaretWord(element, event.key === 'ArrowLeft' ? -1 : 1, event.shiftKey);
            return;
        }

        if (event.key === 'Home' && event.ctrlKey) {
            event.preventDefault();
            focusOrSelectHome(event.shiftKey);
            return;
        }

        if ((event.key === 'Home' || event.key === 'End') && event.shiftKey && hasCustomSelection()) {
            event.preventDefault();
            extendSelectionToLineBoundary(element, event.key === 'End');
            return;
        }

        if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') {
            event.preventDefault();
            moveCaretHorizontal(element, event.key === 'ArrowLeft' ? -1 : 1, event.shiftKey);
            return;
        }

        if (event.key === 'ArrowUp') {
            startKeyboardVerticalRepeat(event, element, -1);
            return;
        }

        if (event.key === 'ArrowDown') {
            startKeyboardVerticalRepeat(event, element, 1);
            return;
        }

        if (event.key === 'PageUp') {
            event.preventDefault();
            commitLine(element);
            const pageLines = Math.max(1, Math.floor(scrollContainer.clientHeight / viewportController.lineHeight) - 1);
            const currentLineNum = Number(element.dataset.line || state.currentLine || 1);
            const currentCol = getCaretOffset(element);
            const targetLineNum = Math.max(1, currentLineNum - pageLines);
            if (event.shiftKey) {
                const anchor = selectionController.anchor || { line: currentLineNum, column: currentCol };
                selectionController.anchor = anchor;
                selectionController.selection = (anchor.line === targetLineNum && anchor.column === currentCol)
                    ? null
                    : { start: anchor, end: { line: targetLineNum, column: currentCol } };
                state.currentLine = targetLineNum;
                state.currentColumn = currentCol + 1;
                syncCustomSelectionClass();
                queueRender(true);
            } else {
                selectionController.selection = null;
                selectionController.anchor = { line: targetLineNum, column: currentCol };
                state.currentLine = targetLineNum;
                state.currentColumn = currentCol + 1;
                syncCustomSelectionClass();
            }
            setTimeout(() => focusLine(targetLineNum, currentCol, 3 * viewportController.lineHeight), 0);
            return;
        }

        if (event.key === 'PageDown') {
            event.preventDefault();
            commitLine(element);
            const pageLines = Math.max(1, Math.floor(scrollContainer.clientHeight / viewportController.lineHeight) - 1);
            const currentLineNum = Number(element.dataset.line || state.currentLine || 1);
            const currentCol = getCaretOffset(element);
            const targetLineNum = Math.min(state.lineCount, currentLineNum + pageLines);
            if (event.shiftKey) {
                const anchor = selectionController.anchor || { line: currentLineNum, column: currentCol };
                selectionController.anchor = anchor;
                selectionController.selection = (anchor.line === targetLineNum && anchor.column === currentCol)
                    ? null
                    : { start: anchor, end: { line: targetLineNum, column: currentCol } };
                state.currentLine = targetLineNum;
                state.currentColumn = currentCol + 1;
                syncCustomSelectionClass();
                queueRender(true);
            } else {
                selectionController.selection = null;
                selectionController.anchor = { line: targetLineNum, column: currentCol };
                state.currentLine = targetLineNum;
                state.currentColumn = currentCol + 1;
                syncCustomSelectionClass();
            }
            setTimeout(() => focusLine(targetLineNum, currentCol, 3 * viewportController.lineHeight), 0);
            return;
        }

        if ((event.key === ' ' || event.code === 'Space') && !event.ctrlKey && !event.metaKey && !event.altKey) {
            event.preventDefault();
            markNativeBeforeInputHandled(['insertSpace'], 120);
            scheduleModelRepeatEdit('Space', event.repeat);
            return;
        }

        if (event.key === 'Tab') {
            event.preventDefault();
            if (event.shiftKey || hasCustomSelection()) {
                changeLineIndent(event.shiftKey ? -1 : 1);
                return;
            }
            insertPlainTextByModel(element, ' '.repeat(state.tabSize));
            return;
        }

        if (isPlainTextKey(event)) {
            const isPhysicalLetterKey = /^Key[A-Z]$/.test(String(event.code || '')) ||
                /^[A-Za-z]$/.test(String(event.key || ''));
            if (activeColumnSelection() && !isPhysicalLetterKey) {
                // Keep the native path available for IME detection. WebView2 can
                // omit beforeinput for punctuation in custom column selections,
                // so use a short fallback that composition/input can cancel.
                // Physical A-Z keys must never use this fallback: Korean IME can
                // expose its first jamo key as a Latin key before compositionstart.
                queueColumnTextInputFallback(event.key, text => {
                    if (imeController.isComposing || !activeColumnSelection()) return;
                    const target = activeEditableElement();
                    if (target?.getAttribute('contenteditable') === 'true') {
                        insertPlainTextByModel(target, text);
                    }
                });
                return;
            }

            // 한글 IME의 첫 keydown이 간헐적으로 물리 영문 키로 노출될 수 있다.
            // 여기서 preventDefault 후 event.key를 직접 삽입하면 그 영문이 확정되므로,
            // 문자 입력은 브라우저의 beforeinput/input 및 composition 흐름에 맡긴다.
            return;
        }

        if (isModelRepeatKey(event)) {
            event.preventDefault();
            const keyName = normalizedModelRepeatKey(event);
            if (keyName === 'Enter') {
                markNativeBeforeInputHandled(['insertLineBreak', 'insertParagraph'], 120);
            } else {
                const column = getCaretOffset(element);
                state.lastDeleteKeyDown = {
                    key: keyName,
                    line: Number(element.dataset.line || state.currentLine || 1),
                    column,
                    time: performance.now()
                };
                markNativeBeforeInputHandled(keyName === 'Backspace'
                    ? ['deleteContentBackward']
                    : ['deleteContentForward']);
                if (backspace && !event.repeat && !event.ctrlKey && !event.metaKey && !event.altKey &&
                    (event.keyCode === 229 || event.key === 'Process' ||
                        containsHangulInputText(lineTextFromElement(element)[column - 1]))) {
                    startImeBackspaceProbe();
                }
            }
            const continueImeBackspace = backspace && imeBackspaceHeld;
            if (backspace) imeBackspaceHeld = false;
            if (backspace && event.repeat && imeBackspaceProbe) startImeBackspaceProbe(0);
            if (!backspace || !imeBackspaceProbe?.repeating) {
                scheduleModelRepeatEdit(keyName, event.repeat, { continueImeBackspace });
            }
            return;
        }

        if (event.key === 'Enter') {
            event.preventDefault();
            markNativeBeforeInputHandled(['insertLineBreak', 'insertParagraph'], 120);
            splitCurrentLine(element);
            return;
        }
    });

    function handleHexEditorKey(event) {
        const key = event.key || '';
        const selection = hexEditorMode.selection;
        const startOffset = selection
            ? Math.max(0, Math.min(Number(selection.startOffset || 0), Number(selection.endOffset || 0)))
            : Math.max(0, Number(hexEditorMode.cursorOffset || 0));

        if (key === 'Backspace' || key === 'Delete') {
            event.preventDefault();
            const length = selection
                ? Math.max(1, Math.abs(Number(selection.endOffset || 0) - Number(selection.startOffset || 0)))
                : 1;
            submitHexEdit(new Array(length).fill(0), startOffset);
            return true;
        }

        const movement = key === 'ArrowLeft' ? -1
            : key === 'ArrowRight' ? 1
                : key === 'ArrowUp' ? -16
                    : key === 'ArrowDown' ? 16
                        : 0;
        if (movement !== 0) {
            event.preventDefault();
            moveHexCursor(Math.max(0, startOffset + movement));
            return true;
        }

        if (hexEditorMode.selectionPane === 'ascii' && key.length === 1 && key.charCodeAt(0) <= 0xFF) {
            event.preventDefault();
            submitHexEdit([key.charCodeAt(0)], startOffset);
            moveHexCursor(startOffset + 1);
            return true;
        }

        if (hexEditorMode.selectionPane === 'hex' && /^[0-9a-f]$/i.test(key)) {
            event.preventDefault();
            const nibble = key.toUpperCase();
            const pending = hexEditorMode.pendingHighNibble;
            if (!pending || pending.offset !== startOffset) {
                hexEditorMode.setPendingHighNibble(startOffset, nibble);
            } else {
                submitHexEdit([parseInt(pending.value + nibble, 16)], startOffset);
                moveHexCursor(startOffset + 1);
            }
            return true;
        }

        return false;
    }

    function moveHexCursor(offset) {
        const safeOffset = Math.max(0, Number(offset || 0));
        hexEditorMode.selectByte(safeOffset, { clearPendingHighNibble: true });
        state.currentLine = Math.floor(safeOffset / 16) + 2;

        const byteIndex = safeOffset % 16;
        const text = state.cache.get(state.currentLine) || '';
        const firstPipe = text.indexOf('|');
        const hexStart = Math.max(0, firstPipe > 0 ? firstPipe - 50 : 11);
        const column = hexEditorMode.selectionPane === 'ascii' && firstPipe >= 0
            ? firstPipe + 1 + byteIndex
            : hexStart + (byteIndex * 3) + (byteIndex >= 8 ? 1 : 0);
        state.currentColumn = column + 1;
        queueRender(true);
        reportCursorAndSelection();
    }

    viewport.addEventListener('keyup', event => {
        if (event.key === 'ArrowUp' || event.key === 'ArrowDown') {
            stopKeyboardVerticalRepeat(event.key);
            clearAutocompleteNavigationKey(event.key);
        }

        if (isModelRepeatKey(event)) {
            releaseModelRepeatKey(normalizedModelRepeatKey(event));
        }

        const element = lineElementFromEvent(event);
        reportCursorAndSelection(element || document.activeElement);

        if (event.key === 'Shift' && hasCustomSelection() && !imeController.isComposing) {
            const sel = normalizeSelection();
            if (sel && !sel.isColumn) {
                if (sel.start.line !== sel.end.line) {
                    prepareMultilineCompositionHost(sel);
                } else {
                    const startTextElement = viewport.querySelector(`.line-row[data-line="${sel.start.line}"] .line-text`);
                    if (startTextElement && document.activeElement !== startTextElement) {
                        focusLine(sel.start.line, sel.start.column);
                    }
                }
            }
        }

        if ((state.autocompleteOnEnter || state.autocompleteOnTab) && !imeController.rangeComposition &&
            element && element.getAttribute('contenteditable') === 'true') {
            const ignoredKeys = [
                'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight',
                'Enter', 'Escape', 'Tab', ' ', 'Shift', 'Control', 'Alt', 'Meta',
                'CapsLock', 'Home', 'End', 'PageUp', 'PageDown', 'Backspace', 'Delete',
                'Process', 'F1', 'F2', 'F3', 'F4', 'F5', 'F6', 'F7', 'F8', 'F9', 'F10', 'F11', 'F12'
            ];
            if (!ignoredKeys.includes(event.key) && event.keyCode !== 229 &&
                !event.ctrlKey && !event.metaKey && !event.altKey) {
                triggerAutocomplete(element);
            }
        }
    });

    document.addEventListener('keyup', event => {
        if (isBackspaceKey(event)) {
            imeBackspaceHeld = false;
            stopImeBackspaceProbe();
            releaseModelRepeatKey('Backspace');
        } else if (isModelRepeatKey(event)) {
            releaseModelRepeatKey(normalizedModelRepeatKey(event));
        }

        if (event.key === 'ArrowUp' || event.key === 'ArrowDown') {
            stopKeyboardVerticalRepeat(event.key);
            clearAutocompleteNavigationKey(event.key);
        } else if (event.key === 'Shift' && keyboardVerticalRepeat.key) {
            keyboardVerticalRepeat.extendSelection = false;
        }
    });

    document.addEventListener('keydown', event => {
        if (event.key === 'Shift' && keyboardVerticalRepeat.key) {
            keyboardVerticalRepeat.extendSelection = true;
        }
    });

    document.addEventListener('compositionstart', () => {
        imeBackspaceHeld = false;
        stopImeBackspaceProbe();
    }, true);
    document.addEventListener('compositionend', event => {
        if (lineElementFromEvent(event) || event.target?.id === 'ime-bypass-textarea') {
            startImeBackspaceProbe(IME_BACKSPACE_TAP_WINDOW_MS);
        }
    });
    viewport.addEventListener('beforeinput', event => {
        if (event.inputType === 'deleteContentBackward' && !event.isComposing && lineElementFromEvent(event)) {
            startImeBackspaceProbe();
        }
    });
    document.addEventListener('pointerdown', stopImeBackspaceProbe, true);

    window.addEventListener('blur', () => {
        imeBackspaceHeld = false;
        stopImeBackspaceProbe();
        stopKeyboardVerticalRepeat();
        resetModelRepeatState();
    });
    document.addEventListener('visibilitychange', () => {
        if (document.hidden) {
            imeBackspaceHeld = false;
            stopImeBackspaceProbe();
            stopKeyboardVerticalRepeat();
            resetModelRepeatState();
        }
    });

    return { handleBackspaceKeyState };
}
