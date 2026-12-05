import {
    contextMenu,
    scrollContainer
} from './editor-dom.js';
import {
    clearMeasuredLineHeights,
    clearPreservedScrollTop,
    configureEditorCoreRuntime,
    lineAt,
    lineTop,
    maximumVirtualScrollTop,
    post,
    prefetchAround,
    queueRender,
    reportCursorAndSelection,
    selectionController,
    setupVirtualHeight,
    state,
    usesCompressedScroll,
    usesFullDocumentRender,
    visualScrollDeltaToScrollTopDelta,
    viewportController
} from './editor-core.js';
import {
    autocompleteState,
    hideAutocomplete,
    insertSelectedCandidate
} from './editor-autocomplete.js';
import { bindContextMenu, hideContextMenu } from './editor-context-menu.js';
import { bindCsvTable, syncCsvHeaderScroll } from './editor-csv-table.js';
import { bindClipboardEvents } from './editor-clipboard-events.js';
import { bindKeyboardEvents } from './editor-keyboard-events.js';
import { bindPointerSelectionEvents } from './editor-pointer-selection-events.js';
import { bindTextInputEvents } from './editor-text-input-events.js';
import { hasCustomSelection } from './editor-selection.js';
import { bindMarkdownTableEvents } from './editor-markdown-table-ui.js';

const SCROLL_REPORT_INTERVAL_MS = 32;

export function bindEditorEvents({
    findReplaceController,
    openFindPanel,
    getPreciseLivePreviewPosition,
    renderer,
    jumpToMarkdownFragment
}) {
    bindMarkdownTableEvents();
    bindTextInputEvents({ renderer });
    const pointerEvents = bindPointerSelectionEvents({ getPreciseLivePreviewPosition, renderer, jumpToMarkdownFragment });
    const keyboardEvents = bindKeyboardEvents({
        openFindPanel,
        cancelDragInteraction: pointerEvents.cancelDragInteraction
    });
    const clipboardEvents = bindClipboardEvents();
    bindContextMenu();
    bindCsvTable();

    document.addEventListener('pointerdown', event => {
        if (!contextMenu.hidden && !contextMenu.contains(event.target)) {
            hideContextMenu();
        }
        const popup = document.getElementById('autocomplete-popup');
        if (autocompleteState.isOpen && popup && !popup.contains(event.target)) {
            hideAutocomplete();
        }
    });

    const autocompletePopup = document.getElementById('autocomplete-popup');
    if (autocompletePopup) {
        autocompletePopup.addEventListener('pointerdown', event => {
            event.preventDefault();
            const button = event.target.closest('.autocomplete-item');
            if (button) {
                const index = Number(button.dataset.index);
                autocompleteState.activeIndex = index;
                insertSelectedCandidate();
            }
        });
    }

    document.addEventListener('keydown', event => {
        if (event.key === 'Escape') {
            hideContextMenu();
            hideAutocomplete();
        }
    });

    let nativeSelectionReportTimer = 0;
    document.addEventListener('selectionchange', () => {
        if (selectionController.isSelecting || hasCustomSelection()) return;
        clearTimeout(nativeSelectionReportTimer);
        nativeSelectionReportTimer = setTimeout(() => {
            reportCursorAndSelection(document.activeElement);
        }, 30);
    });

    let isSyncingScroll = false;
    let lastSetScrollTop = -1;
    let lastProgrammaticScrollTime = 0;
    let scrollWorkFrame = 0;
    let scrollReportTimer = 0;
    let lastScrollReportTime = -Infinity;
    let lastScrollTop = scrollContainer.scrollTop;
    let lastScrollLeft = scrollContainer.scrollLeft;

    function reportScroll() {
        scrollReportTimer = 0;
        if (!state.scrollSyncEnabled || isSyncingScroll || Date.now() - lastProgrammaticScrollTime < 100) {
            return;
        }

        const scrollTop = scrollContainer.scrollTop;
        const firstLine = lineAt(scrollTop);
        lastScrollReportTime = performance.now();
        post({ type: 'editorScroll', firstLine, offset: scrollTop - lineTop(firstLine) });
    }

    function scheduleScrollReport() {
        if (!state.scrollSyncEnabled || scrollReportTimer) return;
        const delay = SCROLL_REPORT_INTERVAL_MS - (performance.now() - lastScrollReportTime);
        if (delay > 0) {
            scrollReportTimer = setTimeout(reportScroll, delay);
        } else {
            reportScroll();
        }
    }

    function handleCompressedWheel(event) {
        if (!usesCompressedScroll() || event.ctrlKey || event.deltaY === 0) return;

        event.preventDefault();
        const visualDelta = event.deltaMode === WheelEvent.DOM_DELTA_LINE
            ? event.deltaY * viewportController.lineHeight
            : event.deltaMode === WheelEvent.DOM_DELTA_PAGE
                ? event.deltaY * Math.max(scrollContainer.clientHeight, viewportController.lineHeight)
                : event.deltaY;
        const maxScrollTop = Math.max(0, scrollContainer.scrollHeight - scrollContainer.clientHeight);
        scrollContainer.scrollTop = Math.min(
            maxScrollTop,
            Math.max(0, scrollContainer.scrollTop + visualScrollDeltaToScrollTopDelta(visualDelta)));
        if (event.deltaX !== 0) {
            scrollContainer.scrollLeft = Math.max(0, scrollContainer.scrollLeft + event.deltaX);
        }
    }

    let interceptsWheel = false;
    function syncWheelScrollMode() {
        const shouldIntercept = usesCompressedScroll();
        if (interceptsWheel === shouldIntercept) return;
        interceptsWheel = shouldIntercept;
        // A non-passive wheel listener blocks native scrolling even if its
        // callback immediately returns. Only huge, compressed documents need
        // custom wheel distances; ordinary files must stay compositor-scrollable.
        if (shouldIntercept) {
            scrollContainer.addEventListener('wheel', handleCompressedWheel, { passive: false });
        } else {
            scrollContainer.removeEventListener('wheel', handleCompressedWheel);
        }
    }
    configureEditorCoreRuntime({ syncWheelScrollMode });
    syncWheelScrollMode();

    // Document zoom is owned by the host so the status bar slider and Ctrl+wheel
    // share one level. WebView2 page zoom is not reachable from the host control,
    // so the page scales itself the same way page zoom does: layout + paint scale.
    const DOCUMENT_ZOOM_MIN = 0.5;
    const DOCUMENT_ZOOM_MAX = 3;
    let documentZoomWheelBound = false;

    window.__txtaiApplyDocumentZoom = function (factor) {
        const next = Number(factor);
        if (!Number.isFinite(next) || next <= 0) return;
        const applied = Math.min(DOCUMENT_ZOOM_MAX, Math.max(DOCUMENT_ZOOM_MIN, next));
        if (Math.abs(applied - 1) < 0.001) {
            document.documentElement.style.removeProperty('zoom');
        } else {
            document.documentElement.style.zoom = String(applied);
        }
    };

    function handleDocumentZoomWheel(event) {
        if (!event.ctrlKey || event.deltaY === 0) return;
        event.preventDefault();
        post({ type: 'shortcut', name: event.deltaY < 0 ? 'documentZoomIn' : 'documentZoomOut' });
    }

    // A wheel listener with { passive: false } blocks compositor scrolling even
    // when it returns immediately, so it is only bound while Ctrl is held down.
    function bindDocumentZoomWheel() {
        if (documentZoomWheelBound) return;
        documentZoomWheelBound = true;
        document.addEventListener('wheel', handleDocumentZoomWheel, { passive: false });
    }

    function unbindDocumentZoomWheel() {
        if (!documentZoomWheelBound) return;
        documentZoomWheelBound = false;
        document.removeEventListener('wheel', handleDocumentZoomWheel);
    }

    window.addEventListener('keydown', event => {
        if (event.key === 'Control') bindDocumentZoomWheel();
    }, { capture: true });
    window.addEventListener('keyup', event => {
        if (event.key === 'Control') unbindDocumentZoomWheel();
    }, { capture: true });
    window.addEventListener('blur', unbindDocumentZoomWheel);

    // Ctrl may already be down when the page gets focus (the key press was then
    // delivered elsewhere), so sniff the wheel passively to bind on demand.
    window.addEventListener('wheel', event => {
        if (event.ctrlKey) bindDocumentZoomWheel();
    }, { capture: true, passive: true });

    // The editor page reloads whenever the tab reloads, so ask the host for the
    // current zoom level instead of keeping a second copy in the page.
    post({ type: 'shortcut', name: 'documentZoomSync' });

    scrollContainer.addEventListener('scroll', () => {
        if (!usesFullDocumentRender()) {
            const maximumScrollTop = maximumVirtualScrollTop();
            if (scrollContainer.scrollTop > maximumScrollTop + 0.5) {
                scrollContainer.scrollTop = maximumScrollTop;
            }
        }

        hideContextMenu();
        if (viewportController.hasPreservedScrollTop &&
            Math.abs(scrollContainer.scrollTop - viewportController.preservedScrollTop) > 1) {
            clearPreservedScrollTop();
        }
        if (scrollWorkFrame) return;

        scrollWorkFrame = requestAnimationFrame(() => {
            scrollWorkFrame = 0;
            const scrollTop = scrollContainer.scrollTop;
            const scrollLeft = scrollContainer.scrollLeft;
            if (lastScrollLeft !== scrollLeft) {
                lastScrollLeft = scrollLeft;
                syncCsvHeaderScroll();
            }
            if (lastScrollTop === scrollTop) return;
            lastScrollTop = scrollTop;
            // All rows of small documents are already loaded and in normal flow.
            // Scrolling them needs neither a cache scan nor another render frame.
            if (!usesFullDocumentRender()) {
                prefetchAround(scrollTop);
            }

            if (lastSetScrollTop !== -1 && Math.abs(scrollTop - lastSetScrollTop) <= 1) {
                return;
            }
            lastSetScrollTop = -1;

            if (Date.now() - lastProgrammaticScrollTime < 100) {
                return;
            }

            scheduleScrollReport();
        });
        // Prefetch and paint in the same frame, with visible-line requests first.
        // Queuing the render inside scrollWorkFrame adds an extra frame of delay.
        if (!usesFullDocumentRender()) queueRender();
    });

    window.addEventListener('resize', () => {
        clearMeasuredLineHeights();
        setupVirtualHeight();
        queueRender(true);
    });
    window.addEventListener('dragstart', event => event.preventDefault(), false);
    window.addEventListener('dragover', event => event.preventDefault(), false);
    window.addEventListener('drop', event => event.preventDefault(), false);

    findReplaceController.bind();
    function beginProgrammaticScroll(targetScrollTop) {
        clearTimeout(scrollReportTimer);
        scrollReportTimer = 0;
        isSyncingScroll = true;
        lastProgrammaticScrollTime = Date.now();
        scrollContainer.scrollTop = targetScrollTop;
        lastSetScrollTop = scrollContainer.scrollTop;

        requestAnimationFrame(() => {
            isSyncingScroll = false;
        });
    }

    function syncHostScroll(firstLine, offset = 0) {
        if (!state.scrollSyncEnabled || !firstLine) {
            return;
        }

        const targetScrollTop = lineTop(firstLine) + (offset || 0);
        if (Math.abs(scrollContainer.scrollTop - targetScrollTop) <= 0.5) {
            lastSetScrollTop = -1;
            return;
        }

        beginProgrammaticScroll(targetScrollTop);
    }

    return {
        suppressNativePaste: clipboardEvents.suppressNativePaste,
        beginProgrammaticScroll,
        handleBackspaceKeyState: keyboardEvents.handleBackspaceKeyState,
        handleOpenableHoverResult: pointerEvents.handleOpenableHoverResult,
        syncHostScroll
    };
}
