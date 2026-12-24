import {
    configureDiagramRenderer, fencedCodeInfo, isFencedCodeClose, renderBlockAt, renderPreviewEmbeds
} from './markdown-preview-renderer.js';
import { shortcutNameFromKeyboardEvent } from './html-preview-frame-bridge.js';

const host = window.chrome.webview;
const history = document.getElementById('history');
const messages = document.getElementById('messages');
const turns = document.getElementById('turns');
const turnTitle = document.getElementById('turn-title');
const sessions = document.getElementById('sessions');
const sessionsTitle = document.getElementById('sessions-title');
const sessionsEmpty = document.getElementById('sessions-empty');
const newSessionButton = document.getElementById('new-session');
const closeAllSessionsButton = document.getElementById('close-all-sessions');
const copyAllButton = document.getElementById('copy-all');
const copyAllText = document.getElementById('copy-all-text');
const copyAllIcon = document.getElementById('copy-all-icon');
const turnPanel = document.querySelector('.turn-panel');
const turnPanelToggle = document.getElementById('turn-panel-toggle');
const turnPanelToggleIcon = document.getElementById('turn-panel-toggle-icon');
const turnPanelNewSession = document.getElementById('turn-panel-new-session');
const turnPanelCopyAll = document.getElementById('turn-panel-copy-all');
const turnPanelCopyAllIcon = document.getElementById('turn-panel-copy-all-icon');
const turnPanelExpand = document.getElementById('turn-panel-expand');
const turnPanelCollapsedKey = 'txtai.agentChat.turnPanel.collapsed';
const composer = document.getElementById('composer');
const promptBox = document.getElementById('prompt');
const voiceButton = document.getElementById('voice');
const voiceStatus = document.getElementById('voice-status');
const sendButton = document.getElementById('send');
const sendIcon = document.getElementById('send-icon');
const clearButton = document.getElementById('clear-prompt');
const attachHint = document.getElementById('attach-hint');
const attachHintText = document.getElementById('attach-hint-text');
const chipBar = document.getElementById('chip-bar');
const chipsRow = document.getElementById('chips');
const clearChipsButton = document.getElementById('clear-chips');
const attachmentBar = document.getElementById('attachment-bar');
const attachmentsRow = document.getElementById('attachments');
const clearAttachmentsButton = document.getElementById('clear-attachments');
const slashPalette = document.getElementById('slash-palette');
const addButton = document.getElementById('composer-add');
const composerMenu = document.getElementById('composer-menu');
const menuAttachButton = document.getElementById('composer-menu-attach');
const menuPlanningButton = document.getElementById('composer-menu-plan');
const menuSubagentsButton = document.getElementById('composer-menu-subagents');
const menuPluginButton = document.getElementById('composer-menu-plugin');
const llmOptionsRow = document.getElementById('llm-options');
const llmFields = document.getElementById('llm-fields');
const modeChipsRow = document.getElementById('mode-chips');
const llmOptionsToggle = document.getElementById('llm-options-toggle');
const llmOptionsSummary = document.getElementById('llm-options-summary');
const llmOptionsToggleIcon = document.getElementById('llm-options-toggle-icon');
const llmMenu = document.getElementById('llm-menu');
const llmProviderField = document.getElementById('llm-provider-field');
const llmModelField = document.getElementById('llm-model-field');
const llmThinkingField = document.getElementById('llm-thinking-field');
const llmProviderLabel = document.getElementById('llm-provider-label');
const llmModelLabel = document.getElementById('llm-model-label');
const llmThinkingLabel = document.getElementById('llm-thinking-label');
const llmProviderValue = document.getElementById('llm-provider-value');
const llmModelValue = document.getElementById('llm-model-value');
const llmThinkingValue = document.getElementById('llm-thinking-value');
const llmCollapsedKey = 'txtai.agentChat.llmOptions.collapsed';
const llmState = { provider: '', model: '', thinking: 'default', thinkingEnabled: false, labels: {} };
const llmItems = { providers: [], models: [], thinkingLevels: [] };
let llmMenuKind = '';
let llmMenuAnchor = null;
let llmMenuLoading = false;
let llmModelsLoading = false;
let llmPendingModelAnchor = null;
let llmCollapsed = true;
const contextRing = document.getElementById('context-ring');
const contextRingFill = document.getElementById('context-ring-fill');
const contextRingCircumference = 2 * Math.PI * 7.5;
const slashCategoryOrder = ['plugin', 'mcp', 'skill', 'preset'];
const timestamp = /^\d{2}:\d{2}:\d{2}[ \t]+(.*)/;
const answerHeader = /^\[(?:Agent Response|assistant: (?:response|final answer))\]:?[ \t]*/i;
const logHeader = /^\[(?:Agent run\]|LLM API:|Tool (?:result|completed|failed)[:\]])/i;
const sectionHeader = /^\[(?:Agent tool call|assistant: (?:tool call|thinking|error)|tool: .+ (?:arguments|result)|Tool result: .+|Global agent rules|Retry detail: .+|Compressed context used for subsequent model requests)\]/i;
const sectionEnd = /^\[End (?:global agent rules|retry detail|compressed context)\]/i;
const markdownOptions = {
    allowHtml: false, allowUnderline: true, autolinkBareUrls: true, deferOpenDiagrams: true, diagramLoadingText: '', renderCharts: true,
    deferLocalImages: true, resolveImageUrl: resolveChatImageUrl
};

// Chromium draws native title tooltips in a separate tooltip window that lands on the pointer and
// briefly resets the mouse cursor to an arrow. Show an in-page tooltip instead; it ignores hit
// testing, so the cursor keeps its shape while the tooltip is visible.
const hoverTip = document.getElementById('hover-tip');
const hoverTipOffsetX = 14;
const hoverTipOffsetY = 18;
// Match the Windows tooltip feel: hover briefly first, and restart the delay on every new target.
const hoverTipDelayMs = 500;
let hoverTipTarget = null;
let hoverTipPending = null;
let hoverTipTimer = 0;
let hoverTipPointerX = 0;
let hoverTipPointerY = 0;

function setTooltip(element, text) {
    if (!element) return;
    const value = text ?? '';
    element.removeAttribute('title');
    if (value) element.dataset.tooltip = value;
    else delete element.dataset.tooltip;
    if (element !== hoverTipTarget) return;
    if (value) showHoverTip(element, hoverTipPointerX, hoverTipPointerY);
    else hideHoverTip();
}

// Also migrates any remaining native tooltip (for example a rendered markdown link title) on hover.
function tooltipOwner(node) {
    const element = node instanceof Element ? node : node?.parentElement;
    if (!element) return null;
    if (element.hasAttribute('title')) setTooltip(element, element.getAttribute('title'));
    return element.closest('[data-tooltip]');
}

function positionHoverTip(x, y) {
    const rect = hoverTip.getBoundingClientRect();
    let left = x + hoverTipOffsetX;
    let top = y + hoverTipOffsetY;
    if (left + rect.width > window.innerWidth - 8) left = Math.max(8, window.innerWidth - rect.width - 8);
    if (top + rect.height > window.innerHeight - 8) top = Math.max(8, y - rect.height - 8);
    hoverTip.style.left = `${left}px`;
    hoverTip.style.top = `${top}px`;
}

function hoverTipText(target) {
    const text = target?.dataset.tooltip;
    // Measure on hover because the chat pane can resize after the model is set.
    if (target === llmModelField && llmModelValue) {
        return llmModelValue.scrollWidth > llmModelValue.clientWidth ? text : '';
    }
    if (target === llmOptionsToggle && llmCollapsed && llmOptionsSummary
        && llmOptionsSummary.scrollWidth > llmOptionsSummary.clientWidth) {
        return [llmOptionsSummary.textContent, text].filter(Boolean).join('\n');
    }
    return text;
}

function showHoverTip(target, x, y) {
    const text = hoverTipText(target);
    if (!text) {
        hideHoverTip();
        return;
    }
    hoverTipTarget = target;
    hoverTip.textContent = text;
    hoverTip.hidden = false;
    positionHoverTip(x, y);
}

function hideHoverTip() {
    hoverTipTarget = null;
    hoverTip.hidden = true;
    hoverTip.textContent = '';
}

function resetHoverTip() {
    if (hoverTipTimer) {
        clearTimeout(hoverTipTimer);
        hoverTipTimer = 0;
    }
    hoverTipPending = null;
    hideHoverTip();
}

document.addEventListener('pointerover', (event) => {
    const target = tooltipOwner(event.target);
    hoverTipPointerX = event.clientX;
    hoverTipPointerY = event.clientY;
    if (!target) {
        resetHoverTip();
        return;
    }
    if (target === hoverTipTarget || target === hoverTipPending) return;
    resetHoverTip();
    hoverTipPending = target;
    hoverTipTimer = window.setTimeout(() => {
        hoverTipTimer = 0;
        const pendingTarget = hoverTipPending;
        hoverTipPending = null;
        if (pendingTarget?.isConnected) showHoverTip(pendingTarget, hoverTipPointerX, hoverTipPointerY);
    }, hoverTipDelayMs);
});

document.addEventListener('pointermove', (event) => {
    hoverTipPointerX = event.clientX;
    hoverTipPointerY = event.clientY;
    if (hoverTipTarget && !hoverTipTarget.isConnected) resetHoverTip();
});

document.addEventListener('pointerout', (event) => {
    const target = tooltipOwner(event.target);
    if (!target || (target !== hoverTipTarget && target !== hoverTipPending)) return;
    if (tooltipOwner(event.relatedTarget) === target) return;
    resetHoverTip();
});

document.addEventListener('pointerdown', resetHoverTip, true);
document.addEventListener('keydown', resetHoverTip, true);
document.addEventListener('scroll', resetHoverTip, true);
window.addEventListener('blur', resetHoverTip);

const drafts = new Map();
const pending = new Map();
const imageLoads = new Map();
const sessionButtons = new Map();
let promptRanges = [];
let pendingPrompts = [];
let hiddenOutput = [];
let messageViews = [];
let jumpLinks = [];
let selectedJump = null;
let selectedSession = null;
let jumpSyncFrame = 0;
let output = '';
let sessionId = null;
let untitledSessionLabel = '';
let runningSessionLabel = '';
let imageWorkspaceKey = null;
let nextImageRequestId = 0;
let composerSessionId = null;
let canSubmit = false;
let sendLabel = '';
let stopLabel = '';
let composing = false;
let voice = null;
let voiceLabels = {};
// Voice Input Live keeps the microphone open and submits each utterance after a short silence.
let voiceLive = false;
let voiceLiveTimer = 0;
const voiceLiveSilenceMs = 1000;
let promptFocusRevision = 0;
let followOutput = true;
let theme = '';
let usePele = false;
let accentColor = '';
let thinkingLabel = '';
let toolStatusPrefixes = [];
let verboseToolPrefix = '';
let liveActivityPrefixes = [];
let chartErrorLabel = '';
let copyLabel = '';
let copiedLabel = '';
let copyFailedLabel = '';
let copyAllLabel = '';
let turnPanelCollapseLabel = '';
let turnPanelExpandLabel = '';
let turnPanelCollapsed = false;
let branchLabel = '';
let userRoleLabel = '';
let assistantRoleLabel = '';
let sessionCopyId = null;
let sessionCopyFeedbackTimer;
let nextCopyId = 0;
let nextCodeCopyId = 0;
const codeCopyButtons = new Map();
let canBranch = false;
let canRewind = false;
let sessionItems = [];
let editLabel = '';
let editSendLabel = '';
let editCancelLabel = '';
let rewindLabel = '';
let planningModeActive = false;
let useSubagentsActive = false;
let planModeChipLabel = '';
let subagentsChipLabel = '';
let planModeChipTooltip = '';
let subagentsChipTooltip = '';

function scrollToEnd() {
    if (followOutput) history.scrollTop = history.scrollHeight;
    queueCurrentJumpSync();
}

function resolveChatImageUrl(source) {
    if (/^data:image\//i.test(source)) return source;
    const scheme = /^[a-z][a-z0-9+.-]*:/i.exec(source)?.[0].toLowerCase();
    if (!imageWorkspaceKey || source.startsWith('//') ||
        (scheme && scheme !== 'file:' && !/^[a-z]:[\\/]/i.test(source))) return '';
    return source;
}

function syncChatImages() {
    const visiblePaths = new Set();
    for (const img of messages.querySelectorAll('img[data-preview-image-source]')) {
        const path = img.dataset.previewImageSource;
        visiblePaths.add(path);
        let load = imageLoads.get(path);
        if (!load) {
            load = { requestId: String(++nextImageRequestId) };
            imageLoads.set(path, load);
            host.postMessage({ action: 'loadImage', workspaceKey: imageWorkspaceKey, requestId: load.requestId, path });
        }
        if (load.failed) replaceChatImageWithAlt(img);
        else if (load.url && img.getAttribute('src') !== load.url) {
            img.src = load.url;
            img.hidden = false;
        }
    }
    for (const [path, load] of imageLoads) {
        if (visiblePaths.has(path)) continue;
        if (load.url) URL.revokeObjectURL(load.url);
        imageLoads.delete(path);
    }
}

function replaceChatImageWithAlt(img) {
    img.replaceWith(document.createTextNode(img.alt || ''));
}

function getImageLoad({ workspaceKey, requestId, path }) {
    const load = imageLoads.get(path);
    return imageWorkspaceKey === workspaceKey && load?.requestId === requestId ? load : null;
}

history.addEventListener('scroll', () => {
    followOutput = history.scrollHeight - history.scrollTop - history.clientHeight < 44;
    queueCurrentJumpSync();
});
const jumpLayoutObserver = new ResizeObserver(queueCurrentJumpSync);
jumpLayoutObserver.observe(history);
jumpLayoutObserver.observe(messages);
messages.addEventListener('load', scrollToEnd, true);
messages.addEventListener('error', event => {
    if (event.target.dataset?.previewImageSource) replaceChatImageWithAlt(event.target);
}, true);

host.addEventListener('sharedbufferreceived', event => {
    const bytes = event.getBuffer();
    try {
        const data = event.additionalData;
        const load = data && getImageLoad(data);
        if (!load || load.url) return;
        load.url = URL.createObjectURL(new Blob([bytes], { type: data.contentType }));
        syncChatImages();
    } finally {
        host.releaseBuffer(bytes);
    }
});

function findInlineLogTag(line) {
    let codeSpanWidth = 0;
    for (const match of line.matchAll(/`+|<(think|thought|tool_call|log_tool_call)\b[^>]*>/gi)) {
        if (!match[1]) {
            if (!codeSpanWidth) codeSpanWidth = match[0].length;
            else if (codeSpanWidth === match[0].length) codeSpanWidth = 0;
        } else if (!codeSpanWidth) {
            return match;
        }
    }
    return null;
}

function hasEscapedMarkdownBlockSyntax(text) {
    return String(text ?? '').split(/\r\n?/).some(line => {
        const trimmed = line.trimStart();
        return /^\\#{1,6}\s/.test(trimmed) ||
            /^\\[-*+]\s/.test(trimmed) ||
            /^\\\|/.test(trimmed) ||
            /^\\(?=`{3,}|~{3,})/.test(trimmed) ||
            /^\d+\\[.)]\s/.test(trimmed);
    });
}

function unescapeMarkdownPunctuation(line) {
    return line.replace(/\\([\s\S])/g, (match, character) => {
        const code = character.charCodeAt(0);
        const isPunctuation = (code >= 33 && code <= 47) || (code >= 58 && code <= 64) ||
            (code >= 91 && code <= 96) || (code >= 123 && code <= 126);
        return isPunctuation ? character : match;
    });
}

function decodeEscapedMarkdownLine(line, preserveLeadingQuote = false) {
    const literalQuote = preserveLeadingQuote ? /^(\s*)\\>/.exec(line) : null;
    const withoutContinuation = line.endsWith('\\') ? line.slice(0, -1) : line;
    let decoded = unescapeMarkdownPunctuation(withoutContinuation);
    // An escaped leading > is literal text, not a Markdown blockquote.
    if (literalQuote) decoded = `${literalQuote[1]}\\${decoded.slice(literalQuote[1].length)}`;
    return decoded;
}

function assistantBlocks(text) {
    const blocks = [];
    const markdown = [];
    const decodeEscapedMarkdown = hasEscapedMarkdownBlockSyntax(text);
    let lines = [];
    function flushMarkdown() {
        let first = 0;
        let last = lines.length;
        while (first < last && !lines[first].trim()) first++;
        while (last > first && !lines[last - 1].trim()) last--;
        if (first < last) markdown.push(lines.slice(first, last).join('\n'));
        for (let number = 1; number <= lines.length;) {
            const block = renderBlockAt(number, lines.length, lineNumber => lines[lineNumber - 1], markdownOptions);
            if (block?.html) blocks.push({ html: block.html });
            number = (block?.endLine ?? number) + 1;
        }
        lines = [];
    }

    let fence = null;
    let inLogSection = false;
    let logTag = null;
    for (let line of text.replace(/\r\n?/g, '\n').split('\n')) {
        if (fence) {
            const fenceLine = decodeEscapedMarkdown ? decodeEscapedMarkdownLine(line) : line;
            lines.push(fenceLine);
            if (isFencedCodeClose(fenceLine, fence)) fence = null;
            continue;
        }
        const label = line.trimStart();
        const activity = timestamp.exec(label);
        if (activity) {
            inLogSection = false;
            logTag = null;
            const message = activity[1];
            if ((thinkingLabel && (message === thinkingLabel ||
                [' ', '.'].includes(message.charAt(thinkingLabel.length)) && message.startsWith(thinkingLabel))) ||
                liveActivityPrefixes.some(prefix => message.startsWith(prefix))) {
                flushMarkdown();
                blocks.push({ activity: line });
            }
            continue;
        }
        const answer = answerHeader.exec(label);
        if (answer) {
            inLogSection = false;
            logTag = null;
            line = label.slice(answer[0].length);
        } else if (sectionHeader.test(label) || (verboseToolPrefix && label.startsWith(verboseToolPrefix))) {
            inLogSection = true;
            continue;
        } else if (sectionEnd.test(label)) {
            inLogSection = false;
            continue;
        } else if (inLogSection || logHeader.test(label) || toolStatusPrefixes.some(prefix => label.startsWith(prefix))) {
            continue;
        }

        if (decodeEscapedMarkdown) {
            line = decodeEscapedMarkdownLine(line, true);
        }
        fence = logTag ? null : fencedCodeInfo(line);
        if (!fence) {
            // Keep prose before or after native inline reasoning and tool-call payloads.
            let visible = '';
            while (line) {
                if (logTag) {
                    const end = line.toLowerCase().indexOf(`</${logTag}>`);
                    if (end < 0) break;
                    line = line.slice(end + logTag.length + 3);
                    logTag = null;
                } else {
                    const start = findInlineLogTag(line);
                    if (!start) {
                        visible += line;
                        break;
                    }
                    visible += line.slice(0, start.index);
                    line = line.slice(start.index + start[0].length);
                    logTag = start[1].toLowerCase();
                }
            }
            line = visible;
        }
        lines.push(line);
    }
    flushMarkdown();
    return { blocks, copyText: markdown.join('\n\n') };
}

// Adds a copy button to every fenced code block so only the code body is copied.
function attachCodeCopyButtons(container) {
    for (const pre of container.querySelectorAll('pre')) {
        if (pre.parentElement?.classList.contains('code-block-copy')) continue;
        const code = pre.querySelector('code');
        const text = code ? code.textContent : '';
        if (!text) continue;
        const wrapper = document.createElement('div');
        wrapper.className = 'code-block-copy';
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'message-copy code-copy';
        button.setAttribute('aria-live', 'polite');
        button.textContent = copyLabel;
        button.setAttribute('aria-label', copyLabel);
        const copyId = `code-${++nextCodeCopyId}`;
        button.addEventListener('click', () => host.postMessage({ action: 'copy', copyId, text }));
        codeCopyButtons.set(copyId, button);
        pre.replaceWith(wrapper);
        wrapper.append(pre, button);
    }
    for (const [copyId, button] of codeCopyButtons) {
        if (!button.isConnected) codeCopyButtons.delete(copyId);
    }
}

function renderAssistant(view, text) {
    const { blocks, copyText } = assistantBlocks(text);
    const content = view.content;
    view.copyText = copyText;
    view.copyButton.hidden = !copyText;
    view.node.hidden = !blocks.length;
    syncBranchButton(view);

    for (const [index, block] of blocks.entries()) {
        let node = content.children[index];
        const workspace = block.html?.includes('data-preview-image-source=') ? imageWorkspaceKey : null;
        if (node && node.blockHtml === block.html && node.activity === block.activity && node.imageWorkspace === workspace) continue;
        if (!node) {
            node = document.createElement('div');
            content.append(node);
        }
        node.blockHtml = block.html;
        node.activity = block.activity;
        node.imageWorkspace = workspace;
        node.className = block.activity === undefined ? 'block' : 'activity';
        if (block.activity === undefined) {
            node.innerHTML = block.html;
            for (const cell of node.querySelectorAll('th, td')) {
                if (cell.textContent.trim().length <= 3) cell.classList.add('short-cell');
            }
            attachCodeCopyButtons(node);
        } else {
            node.textContent = block.activity;
        }
    }
    while (content.children.length > blocks.length) content.lastElementChild.remove();
    void renderPreviewEmbeds(content, scrollToEnd, { errorLabel: chartErrorLabel });
}

function createMessageView(role, start) {
    const node = document.createElement('div');
    node.className = `message ${role}`;
    const content = document.createElement('div');
    content.className = 'message-content';
    const copyButton = document.createElement('button');
    copyButton.type = 'button';
    copyButton.className = 'message-copy';
    copyButton.textContent = copyLabel;
    copyButton.setAttribute('aria-live', 'polite');
    copyButton.hidden = true;
    const editButton = document.createElement('button');
    editButton.type = 'button';
    editButton.className = 'message-copy message-edit';
    editButton.hidden = true;
    const rewindButton = document.createElement('button');
    rewindButton.type = 'button';
    rewindButton.className = 'message-copy message-rewind';
    rewindButton.hidden = true;
    const branchButton = document.createElement('button');
    branchButton.type = 'button';
    branchButton.className = 'message-copy message-branch';
    branchButton.hidden = true;
    const actions = document.createElement('div');
    actions.className = 'message-actions';
    actions.append(copyButton, editButton, rewindButton, branchButton);
    node.append(content, actions);

    const view = {
        node, content, actions, role, start, copyButton, editButton, rewindButton, branchButton,
        copyId: String(++nextCopyId), copyText: '', editing: false, editor: null
    };
    copyButton.addEventListener('click', () => {
        if (view.copyText) {
            host.postMessage({ action: 'copy', copyId: view.copyId, text: view.copyText });
        }
    });
    editButton.addEventListener('click', () => beginEdit(view));
    rewindButton.addEventListener('click', () => rewindTo(view));
    branchButton.addEventListener('click', () => {
        if (view.role !== 'assistant' || view.end == null || !sessionId) return;
        host.postMessage({ action: 'branch', sessionId, offset: view.end });
    });
    syncBranchButton(view);
    syncEditButtons(view);
    return view;
}

function syncBranchButton(view) {
    const visible = view.role === 'assistant' && canBranch && !!branchLabel && !view.node.hidden;
    view.branchButton.textContent = branchLabel;
    view.branchButton.setAttribute('aria-label', branchLabel);
    view.branchButton.hidden = !visible;
}

function isCurrentSessionRunning() {
    return sessionItems.some(item => item.id === sessionId && item.isRunning);
}

// While the current session is running and no follow-up text is pending, the composer button stops the run.
function isStopMode() {
    return canSubmit && !!sessionId && isCurrentSessionRunning() && !promptBox.value.trim();
}

function setMessageButton(button, label, visible) {
    if (!label || !visible) {
        button.hidden = true;
        return;
    }
    if (button.textContent !== label) {
        button.textContent = label;
        button.setAttribute('aria-label', label);
    }
    button.hidden = false;
}

function syncEditButtons(view) {
    const running = isCurrentSessionRunning();
    const editable = view.role === 'user' && view.start != null && !!view.copyText && canSubmit && !running && !view.editing;
    const rewindable = (view.role === 'user' || view.role === 'workspace') &&
        view.start != null && canRewind && !running && !view.editing;
    setMessageButton(view.editButton, editLabel, editable);
    setMessageButton(view.rewindButton, rewindLabel, rewindable);
}

function rewindTo(view) {
    if (view.start == null || !sessionId || view.rewindButton.hidden) return;
    host.postMessage({ action: 'rewindPrompt', sessionId, offset: view.start,
        prompt: view.role === 'workspace' ? '' : view.copyText ?? '' });
}

function beginEdit(view) {
    if (view.role !== 'user' || view.start == null || view.editing) return;
    const editor = ensureEditor(view);
    view.editing = true;
    view.node.classList.add('editing');
    editor.input.value = view.copyText;
    editor.node.hidden = false;
    view.content.hidden = true;
    // Keep the copy action on the same row as cancel/send instead of above the editor.
    if (view.copyText) {
        editor.actions.prepend(view.copyButton);
        view.copyButton.hidden = false;
    }
    resizeEditorInput(editor.input);
    syncEditButtons(view);
    syncEditorButtons(view);
    editor.input.focus();
    editor.input.setSelectionRange(editor.input.value.length, editor.input.value.length);
}

function endEdit(view) {
    if (!view.editing) return;
    view.editing = false;
    view.node.classList.remove('editing');
    if (view.editor) {
        view.editor.node.hidden = true;
        view.actions.insertBefore(view.copyButton, view.editButton);
    }
    view.content.hidden = false;
    view.copyButton.hidden = !view.copyText;
    syncEditButtons(view);
}

function ensureEditor(view) {
    if (view.editor) return view.editor;
    const node = document.createElement('div');
    node.className = 'message-editor';
    node.hidden = true;
    const input = document.createElement('textarea');
    input.className = 'message-editor-input';
    input.rows = 2;
    input.spellcheck = false;
    const actions = document.createElement('div');
    actions.className = 'message-editor-actions';
    const cancelButton = document.createElement('button');
    cancelButton.type = 'button';
    cancelButton.className = 'message-copy';
    const sendButton = document.createElement('button');
    sendButton.type = 'button';
    sendButton.className = 'message-copy message-editor-send';
    actions.append(cancelButton, sendButton);
    node.append(input, actions);
    view.node.append(node);

    const editor = { node, input, actions, cancelButton, sendButton, composing: false };
    view.editor = editor;
    cancelButton.addEventListener('click', () => endEdit(view));
    sendButton.addEventListener('click', () => submitEdit(view));
    input.addEventListener('input', () => {
        resizeEditorInput(input);
        syncEditorButtons(view);
    });
    input.addEventListener('compositionstart', () => { editor.composing = true; });
    input.addEventListener('compositionend', () => { editor.composing = false; });
    input.addEventListener('keydown', event => {
        if (event.key === 'Escape') {
            event.preventDefault();
            endEdit(view);
            return;
        }
        if (event.key !== 'Enter' || event.shiftKey || event.isComposing || editor.composing || event.keyCode === 229) return;
        event.preventDefault();
        submitEdit(view);
    });
    syncEditorButtons(view);
    return editor;
}

function syncEditorButtons(view) {
    const editor = view.editor;
    if (!editor) return;
    if (editor.cancelButton.textContent !== editCancelLabel) {
        editor.cancelButton.textContent = editCancelLabel;
        editor.cancelButton.setAttribute('aria-label', editCancelLabel);
    }
    if (editor.sendButton.textContent !== editSendLabel) {
        editor.sendButton.textContent = editSendLabel;
        editor.sendButton.setAttribute('aria-label', editSendLabel);
    }
    editor.sendButton.disabled = !editor.input.value.trim();
}

function resizeEditorInput(input) {
    input.style.height = 'auto';
    input.style.height = `${input.scrollHeight}px`;
}

function submitEdit(view) {
    const editor = view.editor;
    if (!editor || !sessionId || view.start == null) return;
    const prompt = editor.input.value.trim();
    if (!prompt) {
        editor.input.focus();
        return;
    }
    const offset = view.start;
    view.copyText = prompt;
    view.content.textContent = prompt;
    endEdit(view);
    host.postMessage({ action: 'editPrompt', sessionId, offset, prompt });
}

function renderConversation(offset, renderAll) {
    const nextViews = [];
    let index = 0;
    let hiddenIndex = 0;

    function visibleOutput(start, end) {
        let text = '';
        let position = start;
        while (hiddenIndex < hiddenOutput.length && hiddenOutput[hiddenIndex].end <= start) hiddenIndex++;
        for (let i = hiddenIndex; i < hiddenOutput.length && hiddenOutput[i].start < end; i++) {
            const { start: hiddenStart, end: hiddenEnd } = hiddenOutput[i];
            if (hiddenStart > position) text += output.slice(position, hiddenStart);
            position = hiddenEnd;
        }
        return text + (position < end ? output.slice(position, end) : '');
    }

    function show(role, start, end, userText = '', preamble = '') {
        const previous = messageViews[index];
        let view = previous;
        const reusable = previous?.role === role && previous.start === start;
        if (!reusable) {
            view = createMessageView(role, start);
            if (previous) previous.node.replaceWith(view.node);
            else messages.append(view.node);
        }
        if (role === 'user' || role === 'workspace') {
            if (!view.editing && view.copyText !== userText) view.content.textContent = userText;
            view.copyText = userText;
            view.copyButton.hidden = role === 'workspace' || !userText;
            view.node.hidden = !userText;
            syncEditButtons(view);
        } else if (!reusable || renderAll || view.end !== end || offset < end) {
            renderAssistant(view, preamble + visibleOutput(start, end));
        }
        view.end = end;
        nextViews.push(view);
        index++;
        return view;
    }

    const targets = [];
    for (const [turn, range] of promptRanges.entries()) {
        if (range.isWorkspaceChange) {
            if (turn === 0 && range.start > 0) show('assistant', 0, range.start);
            show('workspace', range.start, range.end, range.text);
        } else {
            targets.push(show('user', range.start, range.end, range.text));
        }
        const end = promptRanges[turn + 1]?.start ?? output.length;
        show('assistant', range.end, end, '', turn === 0 && !range.isWorkspaceChange ? visibleOutput(0, range.start) : '');
    }
    if (!promptRanges.length) show('assistant', 0, output.length);
    for (const text of pendingPrompts) targets.push(show('user', null, null, text));
    for (; index < messageViews.length; index++) messageViews[index].node.remove();
    messageViews = nextViews;
    syncChatImages();
    return targets;
}

function jumpTop(target) {
    const margin = Number.parseFloat(getComputedStyle(target).scrollMarginTop) || 0;
    return target.getBoundingClientRect().top - margin;
}

function findCurrentJump() {
    if (!jumpLinks.length) return null;
    const lastScrollTop = history.scrollHeight - history.clientHeight;
    // The last request may be too close to the end to reach the top of the viewport.
    if (lastScrollTop > 0 && history.scrollTop >= lastScrollTop - 1) return jumpLinks.at(-1).button;

    const top = history.getBoundingClientRect().top + history.clientTop;
    let first = 0;
    let end = jumpLinks.length;
    while (first < end) {
        const middle = Math.floor((first + end) / 2);
        if (jumpTop(jumpLinks[middle].target) <= top + 1) first = middle + 1;
        else end = middle;
    }
    return jumpLinks[Math.max(0, first - 1)].button;
}

function queueCurrentJumpSync() {
    if (jumpSyncFrame) return;
    jumpSyncFrame = requestAnimationFrame(() => {
        jumpSyncFrame = 0;
        if (!history.clientHeight) return;
        const current = findCurrentJump();
        if (current === selectedJump) return;
        selectedJump?.removeAttribute('aria-current');
        selectedJump = current;
        if (!current) return;

        current.setAttribute('aria-current', 'location');
        revealSidebarButton(turns, current);
    });
}

function revealSidebarButton(list, button) {
    const top = list.getBoundingClientRect().top + list.clientTop;
    const bottom = top + list.clientHeight;
    const bounds = button.getBoundingClientRect();
    if (bounds.top < top) list.scrollTop += bounds.top - top;
    else if (bounds.bottom > bottom) list.scrollTop += bounds.bottom - bottom;
}

function showJumpLinks(targets) {
    const visibleTargets = targets.filter(({ node }) => !node.hidden);
    for (const [index, { node: target, copyText }] of visibleTargets.entries()) {
        const text = copyText.trim().replace(/\s+/g, ' ');
        const excerpt = text.slice(0, 200);
        const existing = jumpLinks[index];
        if (existing?.target === target && existing.excerpt === excerpt) continue;
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'turn-link';
        const label = `${index + 1}. ${excerpt}`;
        button.setAttribute('aria-label', label);
        setTooltip(button, label);
        const number = document.createElement('span');
        number.className = 'turn-number';
        number.textContent = String(index + 1);
        const summary = document.createElement('span');
        summary.className = 'turn-excerpt';
        summary.textContent = excerpt;
        button.append(number, summary);
        button.addEventListener('click', () => {
            followOutput = false;
            history.scrollTop += jumpTop(target) - history.getBoundingClientRect().top - history.clientTop;
            queueCurrentJumpSync();
        });
        if (existing) existing.button.replaceWith(button);
        else turns.append(button);
        jumpLinks[index] = { target, excerpt, button };
    }
    while (jumpLinks.length > visibleTargets.length) jumpLinks.pop().button.remove();
}

function syncSessionSelection() {
    const current = sessionButtons.get(sessionId);
    if (selectedSession === current) return;
    selectedSession?.removeAttribute('aria-current');
    selectedSession = current;
    if (current) {
        current.setAttribute('aria-current', 'true');
        revealSidebarButton(sessions, current);
    }
}

function showSessions(items) {
    sessionItems = items;
    const visibleIds = new Set(items.map(item => item.id));
    for (const [id, button] of sessionButtons) {
        if (visibleIds.has(id)) continue;
        button.remove();
        sessionButtons.delete(id);
    }

    let cursor = sessions.firstElementChild;
    for (const { id, title, canSelect, isRunning, completedNotificationCount, branch } of items) {
        let button = sessionButtons.get(id);
        if (!button) {
            button = document.createElement('button');
            button.type = 'button';
            button.className = 'session-link';
            const name = document.createElement('span');
            name.className = 'session-name';
            const status = document.createElement('span');
            status.className = 'session-status';
            status.setAttribute('aria-hidden', 'true');
            const connector = document.createElement('span');
            connector.className = 'session-connector';
            connector.setAttribute('aria-hidden', 'true');
            button.append(name, status, connector);
            button.addEventListener('click', () => {
                if (sessionId !== id) host.postMessage({ action: 'selectSession', sessionId: id });
            });
            sessionButtons.set(id, button);
        }
        const name = title || untitledSessionLabel;
        const label = isRunning ? `${name} (${runningSessionLabel})` : name;
        if (button.firstElementChild.textContent !== name) button.firstElementChild.textContent = name;
        setTooltip(button, label);
        button.setAttribute('aria-label', label);
        button.disabled = !canSelect;
        button.dataset.branch = branch;
        button.classList.toggle('session-running', isRunning);
        button.classList.toggle('session-unread', completedNotificationCount > 0);
        if (button !== cursor) sessions.insertBefore(button, cursor);
        cursor = button.nextElementSibling;
    }
    sessionsEmpty.hidden = items.length > 0;
    closeAllSessionsButton.disabled = items.length === 0;
    syncSessionSelection();
    syncComposer();
}

function setCopyAllLabel(label, icon = '⧉') {
    copyAllText.textContent = label;
    copyAllIcon.textContent = icon;
    turnPanelCopyAllIcon.textContent = icon;
    copyAllButton.setAttribute('aria-label', label);
    setTooltip(copyAllButton, label);
    turnPanelCopyAll.setAttribute('aria-label', label);
    setTooltip(turnPanelCopyAll, label);
}

function syncTurnPanelToggle() {
    const toggleLabel = turnPanelCollapsed ? turnPanelExpandLabel : turnPanelCollapseLabel;
    turnPanelToggle.setAttribute('aria-expanded', turnPanelCollapsed ? 'false' : 'true');
    turnPanelToggle.setAttribute('aria-label', toggleLabel);
    setTooltip(turnPanelToggle, toggleLabel);
    turnPanelToggleIcon.textContent = turnPanelCollapsed ? '\uE76B' : '\uE76C';
    turnPanelExpand.setAttribute('aria-label', turnPanelExpandLabel);
    setTooltip(turnPanelExpand, turnPanelExpandLabel);
}

function setTurnPanelCollapsed(collapsed) {
    turnPanelCollapsed = collapsed;
    document.body.classList.toggle('turn-panel-collapsed', turnPanelCollapsed);
    syncTurnPanelToggle();
}

function toggleTurnPanel(collapsed) {
    setTurnPanelCollapsed(collapsed);
    try {
        localStorage.setItem(turnPanelCollapsedKey, turnPanelCollapsed ? '1' : '0');
    } catch {
        // Storage can be unavailable; the collapsed state then only lasts for the page.
    }
}

turnPanelToggle.addEventListener('click', () => toggleTurnPanel(!turnPanelCollapsed));
turnPanelExpand.addEventListener('click', () => toggleTurnPanel(false));

try {
    turnPanelCollapsed = localStorage.getItem(turnPanelCollapsedKey) === '1';
} catch {
    turnPanelCollapsed = false;
}
setTurnPanelCollapsed(turnPanelCollapsed);

function copyAllTurns() {
    const entries = messageViews.filter(view => view.role !== 'workspace' && view.copyText);
    if (!entries.length) return;
    const text = entries.map(view => {
        const role = view.role === 'user' ? userRoleLabel : assistantRoleLabel;
        return `## ${role}\n\n${view.copyText}`;
    }).join('\n\n');
    sessionCopyId = String(++nextCopyId);
    host.postMessage({ action: 'copy', copyId: sessionCopyId, text });
}

copyAllButton.addEventListener('click', copyAllTurns);
turnPanelCopyAll.addEventListener('click', copyAllTurns);

function startNewSession() {
    host.postMessage({ action: 'newSession' });
}

newSessionButton.addEventListener('click', startNewSession);
turnPanelNewSession.addEventListener('click', startNewSession);

closeAllSessionsButton.addEventListener('click', () => {
    host.postMessage({ action: 'closeAllSessions' });
});

function createModeChip(label, tooltip) {
    const chip = document.createElement('span');
    chip.className = 'composer-mode-chip';
    chip.textContent = label ?? '';
    setTooltip(chip, tooltip || label || '');
    return chip;
}

// Mode badges sit at the far left of the row under the input box and mirror the
// composer menu toggles, so the active modes stay visible while typing.
function showModeChips(planningMode, useSubagents) {
    planningModeActive = planningMode === true;
    useSubagentsActive = useSubagents === true;
    if (!modeChipsRow) return;
    modeChipsRow.replaceChildren();
    if (planningModeActive) modeChipsRow.append(createModeChip(planModeChipLabel, planModeChipTooltip));
    if (useSubagentsActive) modeChipsRow.append(createModeChip(subagentsChipLabel, subagentsChipTooltip));
    modeChipsRow.hidden = modeChipsRow.childElementCount === 0;
}

function showChips(items) {
    const entries = Array.isArray(items) ? items : [];
    chipsRow.replaceChildren();
    for (const entry of entries) {
        const chip = document.createElement('span');
        chip.className = 'composer-chip';
        const label = document.createElement('span');
        label.className = 'composer-chip-label';
        label.textContent = entry.label ?? entry.name ?? '';
        const remove = document.createElement('button');
        remove.type = 'button';
        remove.className = 'composer-chip-remove';
        remove.textContent = '\u00d7';
        const removeLabel = entry.removeTooltip || entry.label || entry.name || '';
        setTooltip(remove, removeLabel);
        remove.setAttribute('aria-label', removeLabel);
        remove.addEventListener('click', () => {
            host.postMessage({ action: 'removeChip', kind: entry.kind, name: entry.name });
        });
        chip.append(label, remove);
        chipsRow.append(chip);
    }
    chipBar.hidden = chipsRow.childElementCount === 0;
}

function showAttachments(items) {
    const entries = Array.isArray(items) ? items : [];
    attachmentsRow.replaceChildren();
    for (const entry of entries) {
        const chip = document.createElement('span');
        chip.className = 'composer-attachment';
        const label = document.createElement('span');
        label.className = 'composer-attachment-label';
        label.textContent = entry.label ?? '';
        setTooltip(chip, [entry.label, entry.detail, entry.token].filter(Boolean).join(' · '));
        const remove = document.createElement('button');
        remove.type = 'button';
        remove.className = 'composer-attachment-remove';
        remove.textContent = '\u00d7';
        const removeLabel = entry.removeTooltip || entry.label || '';
        setTooltip(remove, removeLabel);
        remove.setAttribute('aria-label', removeLabel);
        remove.addEventListener('click', () => {
            host.postMessage({ action: 'removeAttachment', id: entry.id });
        });
        chip.append(label, remove);
        attachmentsRow.append(chip);
    }
    attachmentBar.hidden = attachmentsRow.childElementCount === 0;
}

// The ring next to the session title grows with the estimated context usage.
function showContextUsage(ratio, percent, label) {
    if (!contextRing || !contextRingFill) return;
    const clamped = Math.min(Math.max(typeof ratio === 'number' ? ratio : 0, 0), 1);
    contextRingFill.style.strokeDashoffset = `${(contextRingCircumference * (1 - clamped)).toFixed(2)}`;
    contextRing.setAttribute('aria-valuenow', String(Number.isFinite(percent) ? percent : 0));
    const text = label ?? '';
    contextRing.setAttribute('aria-valuetext', text);
    setTooltip(contextRing, text);
}

clearChipsButton.addEventListener('click', () => {
    host.postMessage({ action: 'clearChips' });
});

clearAttachmentsButton.addEventListener('click', () => {
    host.postMessage({ action: 'clearAttachments' });
});

function menuCheck(button) {
    return button.querySelector('.composer-menu-check');
}

function menuLabel(button) {
    return button.querySelector('.composer-menu-label');
}

function setMenuToggleState(button, active, enabled) {
    button.classList.toggle('active', active);
    button.setAttribute('aria-checked', active ? 'true' : 'false');
    button.disabled = !enabled;
    menuCheck(button).textContent = active ? '\u2713' : '';
}

function positionComposerMenu() {
    if (composerMenu.hidden || composer.hidden) return;
    const rect = addButton.getBoundingClientRect();
    const width = composerMenu.offsetWidth;
    const maxLeft = Math.max(8, window.innerWidth - width - 8);
    composerMenu.style.left = `${Math.round(Math.min(Math.max(rect.left, 8), maxLeft))}px`;
    composerMenu.style.top = `${Math.round(Math.max(8, rect.top - composerMenu.offsetHeight - 6))}px`;
}

function openComposerMenu() {
    if (composer.hidden || addButton.disabled) return;
    closeSlashPalette();
    composerMenu.hidden = false;
    addButton.setAttribute('aria-expanded', 'true');
    positionComposerMenu();
}

function closeComposerMenu() {
    if (composerMenu.hidden) return;
    composerMenu.hidden = true;
    addButton.setAttribute('aria-expanded', 'false');
}

function toggleComposerMenu() {
    if (composerMenu.hidden) {
        openComposerMenu();
    } else {
        closeComposerMenu();
    }
}

function insertSlashForPlugin() {
    if (composing || promptBox.disabled || composer.hidden) return;
    cancelVoice();
    const value = promptBox.value;
    const caret = promptBox.selectionStart ?? value.length;
    const head = value.slice(0, caret);
    const insertion = head.length > 0 && !/\s$/.test(head) ? ' /' : '/';
    const next = head + insertion + value.slice(caret);
    const position = head.length + insertion.length;
    drafts.set(composerSessionId, next);
    promptBox.value = next;
    promptBox.focus();
    promptBox.setSelectionRange(position, position);
    syncComposer();
    syncSlashPalette();
}

addButton.addEventListener('click', event => {
    event.preventDefault();
    toggleComposerMenu();
});

menuAttachButton.addEventListener('click', () => {
    closeComposerMenu();
    host.postMessage({ action: 'pickAttachments' });
});

menuPlanningButton.addEventListener('click', () => {
    host.postMessage({ action: 'togglePlanningMode' });
});

menuSubagentsButton.addEventListener('click', () => {
    host.postMessage({ action: 'toggleSubagents' });
});

menuPluginButton.addEventListener('click', () => {
    closeComposerMenu();
    insertSlashForPlugin();
});

window.addEventListener('mousedown', event => {
    if (composerMenu.hidden) return;
    if (composerMenu.contains(event.target) || addButton.contains(event.target)) return;
    closeComposerMenu();
}, true);

window.addEventListener('keydown', event => {
    if (event.key === 'Escape' && !composerMenu.hidden) closeComposerMenu();
}, true);

window.addEventListener('resize', () => {
    if (!composerMenu.hidden) positionComposerMenu();
});

function showVoiceStatus(text = '', listening = false) {
    voiceStatus.textContent = text;
    voiceStatus.hidden = !text;
    voiceStatus.dataset.listening = String(listening);
}

function clearVoiceLiveTimer() {
    if (!voiceLiveTimer) return;
    clearTimeout(voiceLiveTimer);
    voiceLiveTimer = 0;
}

function voiceListeningLabel() {
    return voiceLive && voiceLabels.listeningLive ? voiceLabels.listeningLive : voiceLabels.listening;
}

function setVoiceLive(enabled) {
    if (voiceLive === enabled) return;
    voiceLive = enabled;
    if (!enabled) {
        clearVoiceLiveTimer();
    } else if (voice && !voice.finishing && voiceStatus.dataset.listening === 'true') {
        showVoiceStatus(voiceListeningLabel(), true);
    }
}

// Restart the silence window on every transcript so a pause ends the utterance.
function scheduleVoiceLiveSubmit() {
    clearVoiceLiveTimer();
    if (!voiceLive || !voice || voice.finishing) return;
    voiceLiveTimer = setTimeout(submitVoiceLivePrompt, voiceLiveSilenceMs);
}

function submitVoiceLivePrompt() {
    voiceLiveTimer = 0;
    if (!voiceLive || !voice || voice.finishing || !promptBox.value.trim()) return;
    if (pending.has(sessionId) || composing) {
        // The previous prompt is still being accepted; send the next one right after.
        voiceLiveTimer = setTimeout(submitVoiceLivePrompt, 300);
        return;
    }
    if (!canSubmit || composerSessionId !== sessionId || promptBox.disabled) return;
    composer.requestSubmit();
}

function cancelVoice() {
    if (voice) host.postMessage({ action: 'voiceCancel', requestId: voice.requestId });
    clearVoiceLiveTimer();
    voice = null;
    if (!voiceStatus.hidden) showVoiceStatus();
}

voiceButton.addEventListener('click', event => {
    if (!event.isTrusted || voiceButton.disabled) return;
    if (voice) {
        voice.finishing = true;
        showVoiceStatus(voiceLabels.finishing);
        host.postMessage({ action: 'voiceStop', requestId: voice.requestId });
        promptBox.focus({ preventScroll: true });
    } else {
        closeSlashPalette();
        voice = {
            requestId: crypto.randomUUID(),
            start: promptBox.selectionStart,
            end: promptBox.selectionEnd,
            finishing: false
        };
        showVoiceStatus(voiceLabels.connecting);
        host.postMessage({ action: 'voiceStart', sessionId, requestId: voice.requestId });
    }
    syncComposer();
});

function applyVoiceText(data) {
    if (composing || composerSessionId !== sessionId || !data.text) return;
    // Partial hypotheses replace only the current utterance. Preserve text on either side.
    const prefix = promptBox.value.slice(0, voice.start);
    const text = data.text.replace(/\r\n?/g, '\n');
    const space = /\S$/.test(prefix) && /^[\p{L}\p{N}]/u.test(text) &&
        !/[\p{Script=Han}\p{Script=Hiragana}\p{Script=Katakana}]$/u.test(prefix);
    const insertion = (space ? ' ' : '') + text;
    promptBox.setRangeText(insertion, voice.start, voice.end, 'end');
    voice.end = voice.start + insertion.length;
    if (data.final) voice.start = voice.end;
    drafts.set(composerSessionId, promptBox.value);
    syncComposer();
    scheduleVoiceLiveSubmit();
}

function syncComposer() {
    if (!composing) {
        if (composerSessionId !== sessionId) {
            composerSessionId = sessionId;
            promptBox.value = drafts.get(sessionId) ?? '';
        }
        // Disabling or hiding a focused textarea tears down the WebView2 IME host, which can drop
        // a Korean IME back to alphanumeric mode mid-typing. Defer the state change until the
        // composer loses focus; the send button and submit handler still block unusable prompts.
        if (document.activeElement !== promptBox) {
            composer.hidden = !canSubmit;
            promptBox.disabled = !canSubmit;
        }
    }
    const stopMode = isStopMode();
    sendButton.classList.toggle('composer-stop', stopMode);
    sendIcon.textContent = stopMode ? '■' : '↑';
    const buttonLabel = stopMode ? stopLabel : sendLabel;
    if (buttonLabel && sendButton.getAttribute('aria-label') !== buttonLabel) {
        sendButton.setAttribute('aria-label', buttonLabel);
    }
    sendButton.disabled = stopMode
        ? false
        : !canSubmit || composerSessionId !== sessionId ||
            pending.has(sessionId) || (!composing && !promptBox.value.trim());
    voiceButton.disabled = !canSubmit || composerSessionId !== sessionId ||
        pending.has(sessionId) || !!voice?.finishing;
    const voiceLabel = voice ? voiceLabels.stop : voiceLabels.start;
    if (voiceLabel && voiceButton.getAttribute('aria-label') !== voiceLabel) {
        voiceButton.setAttribute('aria-label', voiceLabel);
        voiceButton.setAttribute('aria-pressed', String(!!voice));
        setTooltip(voiceButton, voiceLabel);
    }
    clearButton.hidden = promptBox.value.length === 0;
    addButton.disabled = !canSubmit || composerSessionId !== sessionId;
    if (addButton.disabled) {
        closeComposerMenu();
    }
    if (composer.hidden || promptBox.disabled) {
        closeSlashPalette();
    }
}

function normalizeLlmItems(items) {
    if (!Array.isArray(items)) return [];
    const seen = new Set();
    const result = [];
    for (const item of items) {
        const value = typeof item === 'string' ? item : item?.value;
        if (!value || seen.has(value)) continue;
        seen.add(value);
        result.push({ value, label: (typeof item === 'string' ? item : item.label) || value });
    }
    return result;
}

function llmThinkingDisplay(value) {
    const entry = llmItems.thinkingLevels.find(item => item.value === value);
    return entry ? entry.label : value;
}

// The collapsed summary keeps the thinking level in English only, matching the
// raw parameter values shown by the providers ("Max", "High", "XHigh", ...).
const llmThinkingEnglish = {
    'default': 'Default',
    'none': 'None',
    'minimal': 'Minimal',
    'disable': 'Disable',
    'low': 'Low',
    'medium': 'Medium',
    'high': 'High',
    'xhigh': 'XHigh',
    'max': 'Max'
};

function llmThinkingSummary(value) {
    if (!value) return '';
    return llmThinkingEnglish[value] ?? value;
}

function syncLlmValues() {
    if (llmProviderValue) llmProviderValue.textContent = llmState.provider;
    if (llmModelValue) llmModelValue.textContent = llmState.model;
    setTooltip(llmModelField, llmState.model);
    if (llmThinkingValue) llmThinkingValue.textContent = llmThinkingDisplay(llmState.thinking);
    if (llmOptionsSummary) {
        const parts = [llmState.provider, llmState.model].filter(Boolean).join(' · ');
        const thinking = llmState.thinkingEnabled ? llmThinkingSummary(llmState.thinking) : '';
        llmOptionsSummary.textContent = llmCollapsed
            ? (parts && thinking ? `${parts} (${thinking})` : parts || (thinking ? `(${thinking})` : ''))
            : '';
        llmOptionsSummary.hidden = !llmCollapsed;
    }
    if (llmOptionsToggle) {
        const tooltip = (llmCollapsed ? llmState.labels.expand : llmState.labels.collapse) ?? '';
        setTooltip(llmOptionsToggle, tooltip);
        llmOptionsToggle.setAttribute('aria-label', tooltip);
    }
}

function setLlmCollapsed(collapsed) {
    llmCollapsed = collapsed;
    if (llmFields) llmFields.hidden = collapsed;
    if (llmOptionsToggle) llmOptionsToggle.setAttribute('aria-expanded', collapsed ? 'false' : 'true');
    if (llmOptionsToggleIcon) llmOptionsToggleIcon.textContent = collapsed ? '\u25BC' : '\u25B2';
    if (collapsed) closeLlmMenu();
    syncLlmValues();
}

function toggleLlmCollapsed() {
    setLlmCollapsed(!llmCollapsed);
    try {
        localStorage.setItem(llmCollapsedKey, llmCollapsed ? '1' : '0');
    } catch {
        // Storage can be unavailable; the collapsed state then only lasts for the page.
    }
}

function closeLlmMenu() {
    if (!llmMenu || llmMenu.hidden) return;
    llmMenu.hidden = true;
    if (llmMenuAnchor) llmMenuAnchor.setAttribute('aria-expanded', 'false');
    llmMenuAnchor = null;
    llmMenuKind = '';
    llmMenuLoading = false;
}

function positionLlmMenu() {
    if (!llmMenu || llmMenu.hidden || !llmMenuAnchor) return;
    const rect = llmMenuAnchor.getBoundingClientRect();
    const maxLeft = Math.max(8, window.innerWidth - llmMenu.offsetWidth - 8);
    llmMenu.style.left = `${Math.round(Math.min(Math.max(rect.left, 8), maxLeft))}px`;
    llmMenu.style.top = `${Math.round(Math.max(8, rect.top - llmMenu.offsetHeight - 6))}px`;
}

function renderLlmMenu() {
    if (!llmMenu) return;
    llmMenu.textContent = '';
    if (llmMenuLoading) {
        const loading = document.createElement('span');
        loading.className = 'composer-menu-loading';
        loading.textContent = llmState.labels.loading ?? '';
        llmMenu.appendChild(loading);
        return;
    }

    const entries = llmMenuKind === 'provider' ? llmItems.providers
        : llmMenuKind === 'model' ? llmItems.models
            : llmItems.thinkingLevels;
    const current = llmMenuKind === 'provider' ? llmState.provider
        : llmMenuKind === 'model' ? llmState.model
            : llmState.thinking;
    const options = current && !entries.some(entry => entry.value === current)
        ? [{ value: current, label: current }, ...entries]
        : entries;

    for (const entry of options) {
        const item = document.createElement('button');
        item.type = 'button';
        item.className = 'composer-menu-item';
        item.setAttribute('role', 'menuitemradio');
        item.setAttribute('aria-checked', entry.value === current ? 'true' : 'false');
        if (entry.value === current) item.classList.add('active');
        const check = document.createElement('span');
        check.className = 'composer-menu-check';
        check.setAttribute('aria-hidden', 'true');
        check.textContent = entry.value === current ? '\u2713' : '';
        const label = document.createElement('span');
        label.className = 'composer-menu-label';
        label.textContent = entry.label || entry.value;
        if (llmMenuKind === 'model') {
            const name = label.textContent;
            setTooltip(item, entry.value && entry.value !== name ? name + '\n' + entry.value : name);
        } else {
            label.title = entry.value;
        }
        item.append(check, label);
        item.addEventListener('click', () => {
            const kind = llmMenuKind;
            closeLlmMenu();
            if (entry.value !== current) postLlmOption(kind, entry.value);
        });
        llmMenu.appendChild(item);
    }
}

function openLlmMenu(kind, anchor) {
    if (!llmMenu || !anchor) return;
    closeComposerMenu();
    closeSlashPalette();
    llmMenuKind = kind;
    llmMenu.dataset.kind = kind;
    llmMenuAnchor = anchor;
    llmMenuLoading = false;
    renderLlmMenu();
    llmMenu.hidden = false;
    anchor.setAttribute('aria-expanded', 'true');
    positionLlmMenu();
}

function postLlmOption(option, value) {
    if (!option || !value) return;
    host.postMessage({ action: 'setLlmOption', option, value });
}

function requestLlmModels(anchor) {
    if (llmModelsLoading) return;
    llmModelsLoading = true;
    llmPendingModelAnchor = anchor;
    if (anchor) {
        anchor.classList.add('loading');
        anchor.setAttribute('aria-busy', 'true');
    }
    host.postMessage({ action: 'requestLlmModels', provider: llmState.provider });
}

function clearLlmModelRequest() {
    llmModelsLoading = false;
    const anchor = llmPendingModelAnchor;
    llmPendingModelAnchor = null;
    if (anchor) {
        anchor.classList.remove('loading');
        anchor.removeAttribute('aria-busy');
    }
    return anchor;
}

function applyLlmModels(data) {
    if (data.provider !== llmState.provider) return;
    const anchor = clearLlmModelRequest();
    llmItems.models = normalizeLlmItems(data.models);
    if (anchor && !llmCollapsed) openLlmMenu('model', anchor);
}

function applyLlmOptions(data) {
    if (!llmOptionsRow) return;
    llmOptionsRow.hidden = false;
    const provider = data.provider ?? '';
    if (provider !== llmState.provider) clearLlmModelRequest();
    llmState.provider = provider;
    llmState.model = data.model ?? '';
    llmState.thinking = data.thinking ?? 'default';
    llmState.thinkingEnabled = data.thinkingEnabled === true;
    llmItems.providers = normalizeLlmItems(data.providers);
    llmItems.models = normalizeLlmItems(data.models);
    llmItems.thinkingLevels = normalizeLlmItems(data.thinkingLevels);
    if (llmThinkingField) {
        llmThinkingField.hidden = !llmState.thinkingEnabled;
        if (!llmState.thinkingEnabled) llmThinkingField.setAttribute('aria-expanded', 'false');
    }
    if (llmMenuKind === 'thinking' && !llmState.thinkingEnabled) closeLlmMenu();
    setLlmCollapsed(llmCollapsed);
    if (!llmMenu.hidden) {
        renderLlmMenu();
        positionLlmMenu();
    }
}

function onLlmFieldClick(kind, anchor) {
    if (llmMenuKind === kind && llmMenu && !llmMenu.hidden) {
        closeLlmMenu();
        return;
    }

    // The first model open fetches the provider's list; later opens reuse the
    // cached list the host keeps, so the menu only appears once it has entries.
    if (kind === 'model' && llmItems.models.length === 0) {
        requestLlmModels(anchor);
        return;
    }

    openLlmMenu(kind, anchor);
}

if (llmProviderField) llmProviderField.addEventListener('click', () => onLlmFieldClick('provider', llmProviderField));
if (llmModelField) llmModelField.addEventListener('click', () => onLlmFieldClick('model', llmModelField));
if (llmThinkingField) llmThinkingField.addEventListener('click', () => onLlmFieldClick('thinking', llmThinkingField));
if (llmOptionsToggle) llmOptionsToggle.addEventListener('click', toggleLlmCollapsed);

window.addEventListener('mousedown', event => {
    if (!llmMenu || llmMenu.hidden) return;
    if (llmMenu.contains(event.target)) return;
    if (llmMenuAnchor && llmMenuAnchor.contains(event.target)) return;
    closeLlmMenu();
}, true);

window.addEventListener('keydown', event => {
    if (event.key === 'Escape' && llmMenu && !llmMenu.hidden) closeLlmMenu();
}, true);

window.addEventListener('resize', () => {
    if (llmMenu && !llmMenu.hidden) positionLlmMenu();
});

try {
    const storedLlmCollapsed = localStorage.getItem(llmCollapsedKey);
    llmCollapsed = storedLlmCollapsed === null ? true : storedLlmCollapsed === '1';
} catch {
    llmCollapsed = true;
}

function prefillComposer(text) {
    if (!text || composing) return;
    cancelVoice();
    drafts.set(sessionId, text);
    composerSessionId = sessionId;
    promptBox.value = text;
    syncComposer();
    if (canSubmit && !promptBox.disabled) {
        promptBox.focus();
        promptBox.setSelectionRange(text.length, text.length);
    }
}

const slashState = { open: false, loaded: false, items: [], matches: [], index: 0, start: 0, end: 0, query: '' };
let slashLabels = { plugin: '', mcp: '', skill: '', preset: '', empty: '', active: '' };

function getSlashToken() {
    // 한글 IME 조합 중에도 팔레트가 실시간으로 걸러지도록 조합 상태로 막지 않는다.
    // 조합 중에는 value/selection/caret을 읽기만 하고 수정하지 않는다.
    if (promptBox.disabled || composer.hidden) return null;
    const value = promptBox.value;
    const caret = promptBox.selectionStart ?? 0;
    if (!composing && promptBox.selectionEnd !== caret) return null;
    let start = caret;
    while (start > 0 && !/\s/.test(value[start - 1])) start--;
    let end = caret;
    if (composing) {
        // 일부 IME는 조합 중 캐럿을 조합 시작 위치로 보고하므로 조합 중인 글자까지 검색어로 본다.
        while (end < value.length && !/\s/.test(value[end])) end++;
    }

    if (start >= end || value[start] !== '/') return null;
    if (start > 0 && !/\s/.test(value[start - 1])) return null;
    return { start, end, query: value.slice(start + 1, end) };
}

function syncSlashPalette() {
    const token = getSlashToken();
    if (!token) {
        closeSlashPalette();
        return;
    }

    const wasOpen = slashState.open;
    slashState.open = true;
    slashState.start = token.start;
    slashState.end = token.end;
    slashState.query = token.query;
    if (!wasOpen) {
        slashState.index = 0;
        host.postMessage({ action: 'paletteRequest' });
    }

    applySlashFilter();
}

function closeSlashPalette() {
    if (!slashState.open && slashPalette.hidden) return;
    slashState.open = false;
    slashState.matches = [];
    slashState.index = 0;
    slashPalette.hidden = true;
    slashPalette.replaceChildren();
}

function applySlashFilter() {
    const query = normalizeSlashText(slashState.query).trim();
    slashState.matches = slashState.items
        .filter(item => matchesSlashQuery(item, query))
        .sort(compareSlashCategories);
    if (slashState.index >= slashState.matches.length) {
        slashState.index = 0;
    }

    renderSlashPalette();
}

// 자모 분리 입력(NFD)과 완성형 입력(NFC)을 같은 결과로 비교한다.
function normalizeSlashText(value) {
    return String(value ?? '').normalize('NFC').toLowerCase();
}

const hangulInitials = 'ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ';

function hangulInitialKeys(text) {
    let keys = '';
    for (const character of text) {
        const code = character.charCodeAt(0);
        if (code >= 0xAC00 && code <= 0xD7A3) {
            keys += hangulInitials[Math.floor((code - 0xAC00) / 588)];
        }
    }
    return keys;
}

function isHangulInitialQuery(query) {
    if (!query) return false;
    for (const character of query) {
        if (!hangulInitials.includes(character)) return false;
    }
    return true;
}

function matchesSlashQuery(item, query) {
    if (!query) return true;
    const category = slashLabels[item.category] || item.category || '';
    const text = `${item.name ?? ''}\n${item.description ?? ''}\n${category}`;
    if (normalizeSlashText(text).includes(query)) return true;
    // 초성만 입력한 경우(예: ㅅㅋ → 스킬)에도 항목을 찾는다.
    return isHangulInitialQuery(query) && hangulInitialKeys(normalizeSlashText(text)).includes(query);
}

function compareSlashCategories(left, right) {
    const leftIndex = slashCategoryOrder.indexOf(left.category);
    const rightIndex = slashCategoryOrder.indexOf(right.category);
    return (leftIndex < 0 ? slashCategoryOrder.length : leftIndex) -
        (rightIndex < 0 ? slashCategoryOrder.length : rightIndex);
}

function renderSlashPalette() {
    if (!slashState.open) {
        closeSlashPalette();
        return;
    }

    slashPalette.replaceChildren();
    if (!slashState.loaded) {
        // The host list has not arrived yet; keep the palette out of the way instead of
        // showing a misleading "no matching items" message.
        slashPalette.hidden = true;
        return;
    }

    if (slashState.matches.length === 0) {
        const empty = document.createElement('p');
        empty.className = 'slash-palette-empty';
        empty.textContent = slashLabels.empty;
        slashPalette.append(empty);
    } else {
        let category = null;
        slashState.matches.forEach((item, index) => {
            if (item.category !== category) {
                category = item.category;
                const header = document.createElement('p');
                header.className = 'slash-palette-group';
                header.textContent = slashLabels[category] || category;
                slashPalette.append(header);
            }

            slashPalette.append(createSlashRow(item, index));
        });
    }

    slashPalette.hidden = false;
    positionSlashPalette();
    const activeRow = slashPalette.querySelector('.slash-palette-item.active');
    if (activeRow) activeRow.scrollIntoView({ block: 'nearest' });
}

function createSlashRow(item, index) {
    const row = document.createElement('button');
    row.type = 'button';
    row.className = 'slash-palette-item' + (index === slashState.index ? ' active' : '');
    row.dataset.index = String(index);
    row.setAttribute('aria-pressed', item.active ? 'true' : 'false');
    setTooltip(row, item.description || item.name || '');
    if (item.active) {
        row.setAttribute('aria-label', `${item.name} (${slashLabels.active})`);
    }

    const check = document.createElement('span');
    check.className = 'slash-palette-check';
    check.setAttribute('aria-hidden', 'true');
    check.textContent = item.active ? '✓' : '';

    const name = document.createElement('span');
    name.className = 'slash-palette-name';
    name.textContent = item.name ?? '';

    const detail = document.createElement('span');
    detail.className = 'slash-palette-detail';
    detail.textContent = item.description ?? '';

    row.append(check, name, detail);
    row.addEventListener('mousedown', event => event.preventDefault());
    row.addEventListener('click', () => chooseSlashItem(index));
    return row;
}

function positionSlashPalette() {
    if (composer.hidden) return;
    const rect = composer.getBoundingClientRect();
    const width = Math.min(Math.max(rect.width, 280), 560);
    const maxLeft = Math.max(12, window.innerWidth - width - 12);
    const left = Math.min(Math.max(rect.left + (rect.width - width) / 2, 12), maxLeft);
    slashPalette.style.left = `${Math.round(left)}px`;
    slashPalette.style.width = `${Math.round(width)}px`;
    slashPalette.style.bottom = `${Math.round(window.innerHeight - rect.top + 8)}px`;
    slashPalette.style.maxHeight = `${Math.max(140, Math.round(rect.top - 24))}px`;
}

function chooseSlashItem(index) {
    const item = slashState.matches[index];
    if (!item) return;
    consumeSlashToken();
    host.postMessage({ action: 'paletteActivate', id: item.id, active: !item.active });
    if (!promptBox.disabled && document.activeElement !== promptBox) {
        promptBox.focus();
    }
}

function consumeSlashToken() {
    cancelVoice();
    const value = promptBox.value;
    const start = slashState.start;
    const end = Math.min(slashState.end, value.length);
    if (value[start] !== '/') {
        closeSlashPalette();
        return;
    }

    const next = value.slice(0, start) + value.slice(end);
    promptBox.value = next;
    promptBox.setSelectionRange(start, start);
    drafts.set(composerSessionId, next);
    closeSlashPalette();
    syncComposer();
}

function handleSlashKeyDown(event) {
    if (!slashState.open || event.isComposing || composing || event.keyCode === 229) return false;
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
        const count = slashState.matches.length;
        if (count === 0) return false;
        const delta = event.key === 'ArrowDown' ? 1 : -1;
        slashState.index = (slashState.index + delta + count) % count;
        renderSlashPalette();
        return true;
    }

    if (event.key === 'Tab' || event.key === 'Enter') {
        if (slashState.matches.length === 0) {
            closeSlashPalette();
            return false;
        }

        chooseSlashItem(slashState.index);
        return true;
    }

    if (event.key === 'Escape') {
        // Esc는 팔레트를 닫으면서 '/'와 이어서 입력한 검색어까지 함께 지운다.
        consumeSlashToken();
        return true;
    }

    return false;
}

window.addEventListener('resize', () => {
    if (slashState.open) positionSlashPalette();
});

// 사용자가 고른 채팅 탭 테마 색상을 현재 밝기 테마에서 읽기 좋은 강조색으로 보정한다.
function parseAccentColor(value) {
    const match = /^#?([0-9a-f]{6})$/i.exec(typeof value === 'string' ? value.trim() : '');
    if (!match) return null;
    const hex = match[1];
    return [parseInt(hex.slice(0, 2), 16), parseInt(hex.slice(2, 4), 16), parseInt(hex.slice(4, 6), 16)];
}

function accentLuminance(rgb) {
    const linear = value => {
        const ratio = value / 255;
        return ratio <= 0.04045 ? ratio / 12.92 : ((ratio + 0.055) / 1.055) ** 2.4;
    };
    return 0.2126 * linear(rgb[0]) + 0.7152 * linear(rgb[1]) + 0.0722 * linear(rgb[2]);
}

function mixAccentColor(rgb, target, ratio) {
    return rgb.map((value, index) => Math.round(value + (target[index] - value) * ratio));
}

function toAccentHex(rgb) {
    return '#' + rgb.map(value => Math.max(0, Math.min(255, value)).toString(16).padStart(2, '0')).join('');
}

function applyAccent() {
    const root = document.documentElement;
    const style = root.style;
    let rgb = parseAccentColor(accentColor);
    if (!rgb) {
        style.removeProperty('--accent');
        style.removeProperty('--on-accent');
        delete root.dataset.accent;
        return;
    }
    const dark = theme === 'Dark';
    const target = dark ? [255, 255, 255] : [0, 0, 0];
    for (let step = 0; step < 8 && (dark ? accentLuminance(rgb) < 0.45 : accentLuminance(rgb) > 0.18); step++) {
        rgb = mixAccentColor(rgb, target, 0.15);
    }
    style.setProperty('--accent', toAccentHex(rgb));
    style.setProperty('--on-accent', accentLuminance(rgb) > 0.42 ? '#122b2a' : '#ffffff');
    root.dataset.accent = 'custom';
}

function update(message) {
    const switched = sessionId !== message.sessionId;
    if (switched || !message.canSubmit) cancelVoice();
    const imageWorkspaceChanged = imageWorkspaceKey !== message.imageWorkspaceKey;
    if (imageWorkspaceChanged) {
        for (const load of imageLoads.values()) {
            if (load.url) URL.revokeObjectURL(load.url);
        }
        imageLoads.clear();
        imageWorkspaceKey = message.imageWorkspaceKey;
    }
    if (switched) {
        sessionId = message.sessionId;
        syncSessionSelection();
        messages.replaceChildren();
        turns.replaceChildren();
        messageViews = [];
        jumpLinks = [];
        selectedJump = null;
        output = '';
        promptRanges = [];
        pendingPrompts = [];
        hiddenOutput = [];
        followOutput = true;
        sessionCopyId = null;
        clearTimeout(sessionCopyFeedbackTimer);
        setCopyAllLabel(copyAllLabel);
    }

    const nextTheme = /dark/i.test(message.theme) ? 'Dark' : 'Light';
    const appearanceChanged = theme !== nextTheme || usePele !== message.usePele;
    if (appearanceChanged) {
        theme = nextTheme;
        usePele = message.usePele;
        document.documentElement.dataset.theme = theme.toLowerCase();
        configureDiagramRenderer(usePele, theme, '', 0, true);
    }

    const nextAccent = typeof message.accent === 'string' ? message.accent : '';
    const accentChanged = accentColor !== nextAccent;
    if (accentChanged) accentColor = nextAccent;
    if (accentChanged || appearanceChanged) {
        applyAccent();
        queueApprovalLayout();
    }

    const nextOutput = output.slice(0, message.offset) + message.text;
    if (message.prompts) promptRanges = message.prompts;
    if (message.pendingPrompts) pendingPrompts = message.pendingPrompts;
    if (message.hiddenOutput) hiddenOutput = message.hiddenOutput;
    if (switched || appearanceChanged || imageWorkspaceChanged || message.prompts || message.pendingPrompts || message.hiddenOutput || nextOutput !== output) {
        const offset = message.hiddenOutput && nextOutput === output ? 0 : message.offset;
        output = nextOutput;
        const targets = renderConversation(offset, appearanceChanged || imageWorkspaceChanged);
        copyAllButton.disabled = !messageViews.some(view => view.copyText);
        turnPanelCopyAll.disabled = copyAllButton.disabled;
        if (switched || message.prompts || message.pendingPrompts) showJumpLinks(targets);
    }
    canSubmit = message.canSubmit;
    canRewind = message.canRewind === true;
    if (canBranch !== canSubmit) {
        canBranch = canSubmit;
        for (const view of messageViews) syncBranchButton(view);
    }
    for (const view of messageViews) syncEditButtons(view);
    syncComposer();
    scrollToEnd();
}

function handoffPromptImeFocus(requestId) {
    if (requestId !== promptFocusRevision || composing || !document.hasFocus() ||
        document.activeElement !== promptBox) return;

    const focusTarget = selectedSession?.isConnected && !selectedSession.disabled ? selectedSession : addButton;
    if (focusTarget.disabled) return;
    const activeSession = composerSessionId;
    // Keep a non-editable control focused for a rendering turn so WebView2 can publish
    // the end of the text input session before the textarea starts a new one.
    focusTarget.focus({ preventScroll: true });
    const revision = promptFocusRevision;
    requestAnimationFrame(() => setTimeout(() => {
        if (revision === promptFocusRevision && activeSession === composerSessionId &&
            !composing && !promptBox.disabled && document.hasFocus() && document.activeElement === focusTarget) {
            promptBox.focus({ preventScroll: true });
        }
    }, 0));
}

window.addEventListener('blur', () => { promptFocusRevision++; });

clearButton.addEventListener('click', () => {
    if (composing) return;
    cancelVoice();
    closeSlashPalette();
    promptBox.value = '';
    drafts.delete(composerSessionId);
    syncComposer();
    if (!promptBox.disabled) {
        promptBox.focus();
    }
});
promptBox.addEventListener('input', () => {
    cancelVoice();
    drafts.set(composerSessionId, promptBox.value);
    syncComposer();
    syncSlashPalette();
});
promptBox.addEventListener('compositionstart', () => {
    cancelVoice();
    promptFocusRevision++;
    composing = true;
    syncComposer();
});
promptBox.addEventListener('compositionend', () => {
    composing = false;
    requestAnimationFrame(() => {
        syncComposer();
        syncSlashPalette();
    });
});
promptBox.addEventListener('blur', () => {
    promptFocusRevision++;
    requestAnimationFrame(syncComposer);
});
window.addEventListener('keydown', event => {
    if (event.defaultPrevented || event.isComposing || composing || event.keyCode === 229) return;
    if (event.key === 'F7') {
        event.preventDefault();
        return;
    }
    const altOnly = event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey;
    const shortcut = altOnly && event.key === 'ArrowLeft' ? 'previousTab'
        : altOnly && event.key === 'ArrowRight' ? 'nextTab'
        : shortcutNameFromKeyboardEvent(event);
    if (!shortcut) return;
    event.preventDefault();
    event.stopPropagation();
    if (!event.repeat) host.postMessage({ action: 'shortcut', name: shortcut });
}, true);
promptBox.addEventListener('keydown', event => {
    if (!handleSlashKeyDown(event)) return;
    event.preventDefault();
    event.stopPropagation();
});
promptBox.addEventListener('keyup', () => {
    if (!composing) syncSlashPalette();
});
promptBox.addEventListener('click', event => {
    if (composing) return;
    syncSlashPalette();
    if (event.isTrusted && event.detail > 0) {
        host.postMessage({ action: 'promptClicked', requestId: promptFocusRevision });
    }
});
promptBox.addEventListener('keydown', event => {
    if (event.defaultPrevented || event.key !== 'Enter' || event.shiftKey || event.isComposing || composing || event.keyCode === 229) return;
    event.preventDefault();
    // An empty composer shows the stop button, so Enter must not cancel the run accidentally.
    if (!promptBox.value.trim()) return;
    composer.requestSubmit();
});
composer.addEventListener('submit', event => {
    event.preventDefault();
    closeSlashPalette();
    if (isStopMode()) {
        host.postMessage({ action: 'stop', sessionId });
        return;
    }
    if (sendButton.disabled || composing || !promptBox.value.trim()) return;
    const prompt = promptBox.value;
    // Voice Input Live keeps the microphone open so the next utterance becomes the next prompt.
    const keepVoice = !!voice && !voice.finishing && voiceLive;
    if (voice && !keepVoice) cancelVoice();
    pending.set(sessionId, prompt);
    followOutput = true;
    host.postMessage({ action: 'submit', sessionId, prompt });
    if (keepVoice) {
        drafts.delete(sessionId);
        promptBox.value = '';
        voice.start = voice.end = 0;
    }
    syncComposer();
});

function hasDraggedFiles(event) {
    const transfer = event.dataTransfer;
    return !!transfer && Array.from(transfer.types ?? []).includes('Files');
}

window.addEventListener('dragenter', event => {
    if (!hasDraggedFiles(event)) return;
    event.preventDefault();
    if (attachHint) attachHint.hidden = false;
}, true);
window.addEventListener('dragover', event => {
    if (!hasDraggedFiles(event)) return;
    event.preventDefault();
    event.stopPropagation();
    if (event.dataTransfer) event.dataTransfer.dropEffect = 'copy';
    if (attachHint) attachHint.hidden = false;
}, true);
window.addEventListener('dragleave', event => {
    if (event.relatedTarget || !attachHint) return;
    attachHint.hidden = true;
}, true);
window.addEventListener('drop', event => {
    if (!hasDraggedFiles(event)) return;
    event.preventDefault();
    event.stopPropagation();
    if (attachHint) attachHint.hidden = true;
    const files = Array.from(event.dataTransfer?.files ?? []);
    if (files.length === 0) return;
    // WebView2 gives the host the absolute path of each dropped file through
    // postMessageWithAdditionalObjects, which the HTML5 File object never exposes.
    host.postMessageWithAdditionalObjects({ action: 'attachFiles' }, files);
}, true);

host.addEventListener('message', ({ data }) => {
    switch (data.action) {
        case 'approvalSpace':
            approvalFraction = Math.max(0, Math.min(1, Number(data.fraction) || 0));
            reserveApprovalSpace();
            break;
        case 'voiceListening':
            if (voice && voice.requestId === data.requestId && !voice.finishing) showVoiceStatus(voiceListeningLabel(), true);
            break;
        case 'voiceText':
            if (voice && voice.requestId === data.requestId) applyVoiceText(data);
            break;
        case 'voiceEnd':
            if (voice && voice.requestId === data.requestId) {
                clearVoiceLiveTimer();
                voice = null;
                showVoiceStatus(data.error ?? '');
                syncComposer();
                if (!composing && !promptBox.disabled && document.activeElement === voiceButton && document.hasFocus()) {
                    promptBox.focus({ preventScroll: true });
                }
            }
            break;
        case 'handoffPromptImeFocus':
            handoffPromptImeFocus(data.requestId);
            break;
        case 'labels':
            document.title = data.title;
            history.setAttribute('aria-label', data.title);
            turnTitle.textContent = data.turns;
            sessionsTitle.textContent = data.sessions;
            sessionsEmpty.textContent = data.emptySessions;
            setTooltip(newSessionButton, data.newSession);
            newSessionButton.setAttribute('aria-label', data.newSession);
            newSessionButton.disabled = false;
            setTooltip(turnPanelNewSession, data.newSession);
            turnPanelNewSession.setAttribute('aria-label', data.newSession);
            turnPanelNewSession.disabled = false;
            setTooltip(closeAllSessionsButton, data.closeAllSessions);
            closeAllSessionsButton.setAttribute('aria-label', data.closeAllSessions);
            turnPanelCollapseLabel = data.sidebarCollapse ?? '';
            turnPanelExpandLabel = data.sidebarExpand ?? '';
            syncTurnPanelToggle();
            untitledSessionLabel = data.untitledSession;
            runningSessionLabel = data.runningSession;
            promptBox.placeholder = data.prompt;
            promptBox.setAttribute('aria-label', data.prompt);
            sendLabel = data.send;
            voiceLabels = {
                start: data.voiceStart, stop: data.voiceStop, connecting: data.voiceConnecting,
                listening: data.voiceListening, listeningLive: data.voiceListeningLive,
                finishing: data.voiceFinishing
            };
            stopLabel = data.stop;
            sendButton.setAttribute('aria-label', data.send);
            syncComposer();
            setTooltip(clearButton, data.clear);
            clearButton.setAttribute('aria-label', data.clear);
            if (llmProviderLabel) llmProviderLabel.textContent = data.llmProvider ?? '';
            if (llmModelLabel) llmModelLabel.textContent = data.llmModel ?? '';
            if (llmThinkingLabel) llmThinkingLabel.textContent = data.llmThinking ?? '';
            if (llmProviderField) llmProviderField.setAttribute('aria-label', data.llmProvider ?? '');
            if (llmModelField) llmModelField.setAttribute('aria-label', data.llmModel ?? '');
            if (llmThinkingField) llmThinkingField.setAttribute('aria-label', data.llmThinking ?? '');
            llmState.labels = {
                loading: data.llmLoading ?? '',
                collapse: data.llmCollapse ?? '',
                expand: data.llmExpand ?? ''
            };
            syncLlmValues();
            thinkingLabel = data.thinking;
            toolStatusPrefixes = data.toolStatusPrefixes.filter(Boolean);
            liveActivityPrefixes = (data.liveActivityPrefixes ?? []).filter(Boolean);
            verboseToolPrefix = data.verboseToolPrefix;
            chartErrorLabel = data.chartErrorLabel;
            copyLabel = data.copy;
            copiedLabel = data.copied;
            copyFailedLabel = data.copyFailed;
            copyAllLabel = data.copyAll;
            branchLabel = data.branch;
            editLabel = data.edit;
            editSendLabel = data.editSend;
            editCancelLabel = data.cancel;
            rewindLabel = data.rewind;
            userRoleLabel = data.userRole;
            assistantRoleLabel = data.assistantRole;
            setTooltip(clearChipsButton, data.clearChips ?? '');
            clearChipsButton.setAttribute('aria-label', data.clearChips ?? '');
            setTooltip(clearAttachmentsButton, data.clearAttachments ?? '');
            clearAttachmentsButton.setAttribute('aria-label', data.clearAttachments ?? '');
            if (attachHintText) attachHintText.textContent = data.attachFiles ?? '';
            setTooltip(addButton, data.composerAdd ?? '');
            addButton.setAttribute('aria-label', data.composerAdd ?? '');
            menuLabel(menuAttachButton).textContent = data.attachFiles ?? '';
            menuLabel(menuPlanningButton).textContent = data.composerPlanningMode ?? '';
            menuLabel(menuSubagentsButton).textContent = data.subagents ?? '';
            planModeChipLabel = data.planModeChip ?? '';
            subagentsChipLabel = data.subagentsChip ?? '';
            planModeChipTooltip = data.composerPlanningMode ?? '';
            subagentsChipTooltip = data.subagents ?? '';
            showModeChips(planningModeActive, useSubagentsActive);
            menuLabel(menuPluginButton).textContent = data.palettePlugin ?? '';
            slashLabels = {
                plugin: data.palettePlugin ?? '',
                mcp: data.paletteMcp ?? '',
                skill: data.paletteSkill ?? '',
                preset: data.palettePreset ?? '',
                empty: data.paletteEmpty ?? '',
                active: data.paletteActive ?? ''
            };
            slashPalette.setAttribute('aria-label', data.prompt ?? '');
            if (slashState.open) renderSlashPalette();
            setCopyAllLabel(copyAllLabel);
            for (const button of codeCopyButtons.values()) {
                button.textContent = copyLabel;
                button.setAttribute('aria-label', copyLabel);
            }
            for (const view of messageViews) {
                syncBranchButton(view);
                syncEditButtons(view);
                syncEditorButtons(view);
            }
            break;
        case 'update':
            update(data);
            break;
        case 'sessions':
            showSessions(data.items);
            break;
        case 'chips':
            showChips(data.items);
            break;
        case 'attachments':
            showAttachments(data.items);
            break;
        case 'paletteItems':
            slashState.items = Array.isArray(data.items) ? data.items : [];
            slashState.loaded = true;
            if (slashState.open) applySlashFilter();
            break;
        case 'composerState':
            setMenuToggleState(menuPlanningButton, data.planningMode === true, data.planningEnabled !== false);
            setMenuToggleState(menuSubagentsButton, data.useSubagents === true, data.subagentsEnabled !== false);
            showModeChips(data.planningMode === true, data.useSubagents === true);
            setVoiceLive(data.voiceLive === true);
            if (!composerMenu.hidden) positionComposerMenu();
            break;
        case 'llmOptions':
            applyLlmOptions(data);
            break;
        case 'llmModels':
            applyLlmModels(data);
            break;
        case 'contextUsage':
            showContextUsage(data.ratio, data.percent, data.label);
            break;
        case 'imageUnavailable': {
            const load = getImageLoad(data);
            if (load) {
                load.failed = true;
                syncChatImages();
                scrollToEnd();
            }
            break;
        }
        case 'font': {
            const style = document.documentElement.style;
            style.setProperty('--chat-font-family', JSON.stringify(data.family));
            style.setProperty('--chat-font-size', `${data.size}px`);
            scrollToEnd();
            break;
        }
        case 'copyResult': {
            if (data.copyId === sessionCopyId) {
                clearTimeout(sessionCopyFeedbackTimer);
                setCopyAllLabel(data.success ? copiedLabel : copyFailedLabel, data.success ? '✓' : '×');
                sessionCopyFeedbackTimer = setTimeout(() => setCopyAllLabel(copyAllLabel), 1600);
                break;
            }
            const codeButton = codeCopyButtons.get(data.copyId);
            if (codeButton) {
                clearTimeout(codeButton.copyFeedbackTimer);
                codeButton.textContent = data.success ? copiedLabel : copyFailedLabel;
                codeButton.copyFeedbackTimer = setTimeout(() => { codeButton.textContent = copyLabel; }, 1600);
                break;
            }
            const view = messageViews.find(message => message.copyId === data.copyId);
            if (!view) break;
            clearTimeout(view.copyFeedbackTimer);
            view.copyButton.textContent = data.success ? copiedLabel : copyFailedLabel;
            view.copyFeedbackTimer = setTimeout(() => { view.copyButton.textContent = copyLabel; }, 1600);
            break;
        }
        case 'submitResult': {
            const sent = pending.get(data.sessionId);
            pending.delete(data.sessionId);
            if (data.accepted && drafts.get(data.sessionId) === sent &&
                (!composing || composerSessionId !== data.sessionId)) {
                drafts.delete(data.sessionId);
                if (composerSessionId === data.sessionId) promptBox.value = '';
            } else if (!data.accepted && sent && composerSessionId === data.sessionId &&
                promptBox.value.length === 0) {
                // Live voice input cleared the composer before the host answered; restore the prompt.
                drafts.set(data.sessionId, sent);
                promptBox.value = sent;
                if (voice) voice.start = voice.end = sent.length;
            }
            syncComposer();
            break;
        }
        case 'rewindResult': {
            if (data.rewound && data.sessionId === sessionId) prefillComposer(data.prompt);
            break;
        }
    }
});

host.postMessage({ action: 'ready' });

// Document zoom: the host owns the level so the status bar slider and Ctrl+wheel
// share one value. The page scales with CSS zoom, and because viewport units do not
// follow CSS zoom the grid is sized explicitly in layout pixels to avoid clipping.
let chatZoom = 1;

// The approval controls live in WinUI. Share only the composer's layout and
// appearance, in viewport fractions so XAML and the page can use different scales.
let approvalFraction = 0;
let approvalFrame = 0;
let lastApprovalLayout = '';

function reserveApprovalSpace() {
    const space = Math.ceil(approvalFraction * window.innerHeight / chatZoom) + (approvalFraction ? 16 : 0);
    const value = space + 'px';
    if (history.style.getPropertyValue('--approval-space') === value) return;
    history.style.setProperty('--approval-space', value);
    scrollToEnd();
}

function queueApprovalLayout() {
    if (approvalFrame) return;
    approvalFrame = requestAnimationFrame(() => {
        approvalFrame = 0;
        const { innerWidth: vw, innerHeight: vh } = window;
        if (!vw || !vh) return;
        const rect = composer.getBoundingClientRect();
        const column = history.getBoundingClientRect();
        const fallbackWidth = Math.min(740 * chatZoom, Math.max(0, column.width - 28 * chatZoom));
        const width = rect.width || fallbackWidth;
        if (!width) return;
        const left = rect.width ? rect.left : column.left + (column.width - width) / 2;
        const top = rect.height ? rect.top : vh - 16 * chatZoom;
        const root = document.documentElement;
        const style = getComputedStyle(root);
        const layout = {
            action: 'composerLayout', left: left / vw, width: width / vw, top: top / vh,
            menuOpen: !composerMenu.hidden || !llmMenu.hidden || !slashPalette.hidden,
            dark: root.dataset.theme === 'dark', custom: root.dataset.accent === 'custom',
            accent: style.getPropertyValue('--accent').trim(),
            onAccent: style.getPropertyValue('--on-accent').trim()
        };
        const signature = JSON.stringify(layout);
        if (signature !== lastApprovalLayout) {
            lastApprovalLayout = signature;
            host.postMessage(layout);
        }
        reserveApprovalSpace();
    });
}

const approvalLayoutObserver = new ResizeObserver(queueApprovalLayout);
approvalLayoutObserver.observe(composer);
approvalLayoutObserver.observe(history);
const approvalMenuObserver = new MutationObserver(queueApprovalLayout);
for (const menu of [composerMenu, llmMenu, slashPalette]) {
    approvalMenuObserver.observe(menu, { attributes: true, attributeFilter: ['hidden'] });
}
window.addEventListener('resize', queueApprovalLayout);
queueApprovalLayout();

function syncChatZoomSize() {
    if (Math.abs(chatZoom - 1) < 0.001) {
        return;
    }

    document.body.style.width = `${window.innerWidth / chatZoom}px`;
    document.body.style.height = `${window.innerHeight / chatZoom}px`;
}

window.__txtaiApplyDocumentZoom = function (factor) {
    const next = Number(factor);
    if (!Number.isFinite(next) || next <= 0) return;
    const applied = Math.min(3, Math.max(0.5, next));
    if (Math.abs(applied - chatZoom) < 0.001) return;
    chatZoom = applied;
    queueApprovalLayout();
    if (Math.abs(applied - 1) < 0.001) {
        document.documentElement.style.removeProperty('zoom');
        document.body.style.removeProperty('width');
        document.body.style.removeProperty('height');
        return;
    }

    document.documentElement.style.zoom = String(applied);
    syncChatZoomSize();
};

window.addEventListener('resize', syncChatZoomSize);

function handleChatZoomWheel(event) {
    if (!event.ctrlKey || !event.deltaY) return;
    event.preventDefault();
    try {
        host.postMessage({ action: 'documentZoom', direction: event.deltaY < 0 ? 1 : -1 });
    } catch { }
}

// A non-passive wheel listener blocks compositor scrolling, so it stays bound only
// while Ctrl is held down.
let chatZoomWheelBound = false;
function bindChatZoomWheel() {
    if (chatZoomWheelBound) return;
    chatZoomWheelBound = true;
    document.addEventListener('wheel', handleChatZoomWheel, { passive: false });
}

function unbindChatZoomWheel() {
    if (!chatZoomWheelBound) return;
    chatZoomWheelBound = false;
    document.removeEventListener('wheel', handleChatZoomWheel);
}

window.addEventListener('keydown', event => {
    if (event.key === 'Control') bindChatZoomWheel();
}, { capture: true });
window.addEventListener('keyup', event => {
    if (event.key === 'Control') unbindChatZoomWheel();
}, { capture: true });
window.addEventListener('blur', unbindChatZoomWheel);
window.addEventListener('wheel', event => {
    if (event.ctrlKey) bindChatZoomWheel();
}, { capture: true, passive: true });
