using System;
using System.Collections.Generic;
using TxtAIEditor.Core.Models;

namespace TxtAIEditor.Controls
{
    internal static class AgentMcpBrowserUseCatalog
    {
        public const string ServerId = "builtin-browser-use";
        public const string ServerName = "Browser Use & Computer Use";

        public static AgentMcpItem CreateMenuItem(bool isSelected, Func<string, string, string> getString)
        {
            return new AgentMcpItem
            {
                Name = ServerName,
                Endpoint = "windows-default-browser",
                Detail = getString("AgentMcpBrowserUseDetail", "내장 플러그인 - Windows 기본 브라우저 조작"),
                IsSelected = isSelected,
                IsBuiltIn = true,
                CanEdit = false,
                CanDelete = false
            };
        }

        public static IReadOnlyList<AgentMcpToolAlias> CreateAliases(EditorSettings settings)
        {
            var aliases = new List<AgentMcpToolAlias>
            {
                CreateAlias("mcp_browser_use_open_url", "open_url", "In foreground mode, open an absolute http, https, file, or about:blank URL in the Windows default browser.", """
                {"type":"object","properties":{"url":{"type":"string"},"newWindow":{"type":"boolean","default":false}},"required":["url"]}
                """),
                CreateAlias("mcp_browser_use_status", "status", "Report the controlled window's title, process, bounds, and browser URL when available.", """
                {"type":"object","properties":{}}
                """),
                CreateAlias("mcp_browser_use_snapshot", "snapshot", "Get the current accessibility tree and element refs. Request a screenshot only for visual context.", """
                {"type":"object","properties":{"maxNodes":{"type":"integer","minimum":20,"maximum":500,"default":180},"includeScreenshot":{"type":"boolean","default":false}}}
                """),
                CreateAlias("mcp_browser_use_search_elements", "search_elements", "Search visible accessibility names and values by case-insensitive substring without a node scan limit. maxResults limits matches returned. Optionally filter by exact role (e.g. hyperlink, button, edit). Returns fresh refs and replaces previous refs.", """
                {"type":"object","properties":{"query":{"type":"string","minLength":1},"role":{"type":"string"},"maxResults":{"type":"integer","minimum":1,"maximum":50,"default":20}},"required":["query"]}
                """),
                CreateAlias("mcp_browser_use_read_page", "read_page", "Read page text and title using UIA in background mode. Foreground mode also reads the URL.", """
                {"type":"object","properties":{"maxCharacters":{"type":"integer","minimum":1000,"maximum":60000,"default":30000}}}
                """),
                CreateAlias("mcp_browser_use_click", "click", "Click a current ref or x/y. For a Paint canvas click that needs the real pointer, set foreground=true and pass the selected windowId. Verify screenshot clicks with capture_target.", """
                {"type":"object","description":"Give ref, or x and y, for the target control.","properties":{"ref":{"type":"string"},"x":{"type":"integer"},"y":{"type":"integer"},"coordinateSpace":{"type":"string","enum":["screenshot","window"],"default":"screenshot","description":"Pixels from the latest capture or from the unscaled window's top left."},"button":{"type":"string","enum":["left","right","middle"],"default":"left"},"clickCount":{"type":"integer","minimum":1,"maximum":3,"default":1},"foreground":{"type":"boolean","default":false,"description":"Use the real pointer for this action only. Requires Computer Use and the selected windowId."},"windowId":{"type":"string","description":"Exact ID of the selected window, required when foreground=true."}}}
                """),
                CreateAlias("mcp_browser_use_drag", "drag", "Draw one or more lines with strokes, or drag between two endpoints with strokes=[]. With UIA background enabled, set foreground=true and pass the selected windowId.", """
                {
                  "type": "object",
                  "properties": {
                    "strokes": {
                      "type": "array",
                      "maxItems": 8,
                      "description": "Use [[[x1,y1],[x2,y2]]] for one line. Each additional line is another array of points. Use at most 128 points total. Nonempty strokes take precedence over endpoints. For a drag using refs or endpoints, omit strokes or use [].",
                      "items": {
                        "type": "array", "minItems": 2, "maxItems": 128,
                        "items": { "type": "array", "minItems": 2, "maxItems": 2, "items": { "type": "integer" } }
                      }
                    },
                    "startRef": {"type":"string"}, "endRef": {"type":"string"},
                    "startX": {"type":"integer"}, "startY": {"type":"integer"},
                    "endX": {"type":"integer"}, "endY": {"type":"integer"},
                    "verify": {"type":"boolean","description":"With image capture enabled, compare pixels along the strokes and attach the result. Defaults to true for Paint and multiple strokes."},
                    "coordinateSpace": {"type":"string","enum":["screenshot","window"],"default":"screenshot","description":"Pixels from the latest capture or from the unscaled window's top left."},
                    "button": {"type":"string","enum":["left","right","middle"],"default":"left"},
                    "foreground": {"type":"boolean","default":false,"description":"Use the real pointer for this action only. Requires Computer Use and the selected windowId."},
                    "windowId": {"type":"string","description":"Exact ID of the selected window, required when foreground=true."}
                  }
                }
                """),
                CreateAlias("mcp_browser_use_type_text", "type_text",
                    settings.BrowserUseUiaDirectExecution
                        ? "Fill a UIA field using its latest ref and replace=true. For web forms, provide submitRef for a visible submit button or suggestion link, or click its latest ref after filling the field. Targets without a writable ValuePattern or native Edit control, such as Word document canvases, fall back to foreground keyboard injection."
                        : "Type Unicode into the control identified by ref, or into the focused control when ref is omitted.",
                    settings.BrowserUseUiaDirectExecution ? """
                    {"type":"object","properties":{"text":{"type":"string"},"ref":{"type":"string","description":"The current writable UIA field, required for browser form input."},"replace":{"type":"boolean","default":false,"description":"Set true to replace a UIA field value."},"submitRef":{"type":"string","description":"Optional current ref of a separate visible submit button or link. Requires ref and replace=true."},"pressEnter":{"type":"boolean","default":false,"description":"Requests Enter for native Edit controls. For a UIA field this fills the field and returns submit guidance unless submitRef is provided."}},"required":["text"]}
                    """ : """
                    {"type":"object","properties":{"text":{"type":"string"},"ref":{"type":"string"},"replace":{"type":"boolean","default":false},"pressEnter":{"type":"boolean","default":false}},"required":["text"]}
                    """),
                CreateAlias("mcp_browser_use_key", "key",
                    settings.BrowserUseUiaDirectExecution
                        ? "Send one unmodified key to an already focused native control in the target window. For web forms, submit with type_text submitRef or click an accessible submit control."
                        : "Send a key or shortcut. Keys include enter, escape, tab, space, backspace, delete, home, end, pageup, pagedown, up, down, left, right, f5, f6, f11, f12, and backtick. Computer Use requires approval for Win+R, Win+X, Win+S and shell shortcuts.",
                    settings.BrowserUseUiaDirectExecution ? """
                    {"type":"object","properties":{"key":{"type":"string"}},"required":["key"]}
                    """ : """
                    {"type":"object","properties":{"key":{"type":"string"},"ctrl":{"type":"boolean","default":false},"alt":{"type":"boolean","default":false},"shift":{"type":"boolean","default":false},"win":{"type":"boolean","default":false,"description":"Only with R, X or S in Computer Use."}},"required":["key"]}
                    """),
                CreateAlias("mcp_browser_use_scroll", "scroll", "Scroll the controlled window. In background mode, give the latest ref for a scrollable area or send wheel input at the window center.", """
                {"type":"object","properties":{"ref":{"type":"string","description":"Optional scroll target from the latest snapshot for background mode."},"deltaY":{"type":"integer","description":"Negative scrolls down, positive scrolls up.","default":-720},"deltaX":{"type":"integer","description":"Horizontal wheel delta.","default":0}}}
                """),
                CreateAlias("mcp_browser_use_navigate", "navigate", "Run a navigation shortcut on the current browser tab in foreground mode.", """
                {"type":"object","properties":{"action":{"type":"string","enum":["back","forward","refresh","stop","home"]}},"required":["action"]}
                """),
                CreateAlias("mcp_browser_use_tab", "tab", "Run a browser tab shortcut in foreground mode.", """
                {"type":"object","properties":{"action":{"type":"string","enum":["new","close","next","previous","reopen"]}},"required":["action"]}
                """),
                CreateAlias("mcp_browser_use_find", "find", "Search the current page using the browser's find box in foreground mode.", """
                {"type":"object","properties":{"text":{"type":"string"},"next":{"type":"boolean","default":false}},"required":["text"]}
                """)
            };

            if (settings.BrowserUseUiaDirectExecution)
            {
                aliases.RemoveAll(alias => alias.ToolName is "open_url" or "navigate" or "tab" or "find" ||
                    (alias.ToolName == "drag" && !settings.BrowserUseComputerUseEnabled));
            }

            if (settings.BrowserUseCaptureEnabled)
            {
                aliases.Insert(2, CreateAlias(
                    "mcp_browser_use_capture",
                    "capture",
                    "Capture the controlled window and attach its screenshot directly.",
                    """
                    {"type":"object","properties":{}}
                    """));
                aliases.Insert(3, CreateAlias(
                    "mcp_browser_use_capture_target",
                    "capture_target",
                    "Preview a red plus on the latest capture and check whether the point currently hits the selected window on screen. Use the same x/y with coordinateSpace=screenshot.",
                    """
                    {"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"}},"required":["x","y"]}
                    """));
            }

            if (settings.BrowserUseComputerUseEnabled)
            {
                aliases.Add(CreateAlias(
                    "mcp_browser_use_list_windows",
                    "list_windows",
                    "List controllable windows and their IDs, excluding TxtAIEditor.",
                    """
                    {"type":"object","properties":{"maxResults":{"type":"integer","minimum":1,"maximum":100,"default":40}}}
                    """));
                aliases.Add(CreateAlias(
                    "mcp_browser_use_focus_window",
                    "focus_window",
                    "Select by window ID, title, or process. In UIA background mode this normally selects only. For a task that needs the real pointer, pass foreground=true with an exact windowId to activate it.",
                    """
                    {"type":"object","properties":{"windowId":{"type":"string","description":"Exact ID from open_app or list_windows. Required when foreground=true."},"title":{"type":"string","description":"Case-insensitive substring."},"process":{"type":"string","description":"Case-insensitive substring."},"foreground":{"type":"boolean","default":false,"description":"Explicitly activate this window. Subsequent actions still use the configured mode unless they request foreground input."}}}
                    """));
                aliases.Add(CreateAlias(
                    "mcp_browser_use_open_app",
                    "open_app",
                    "Launch a Windows app, select its visible window, and return an initial accessibility snapshot.",
                    """
                    {"type":"object","properties":{"target":{"type":"string","description":"App name (e.g. excel or 엑셀), executable, document path, or registered URI."},"arguments":{"type":"string"}},"required":["target"]}
                    """));
            }

            return aliases;
        }

        private static AgentMcpToolAlias CreateAlias(string alias, string toolName, string description, string schema)
        {
            return new AgentMcpToolAlias
            {
                Alias = alias,
                ServerId = ServerId,
                ServerName = ServerName,
                ToolName = toolName,
                Description = description,
                InputSchemaJson = schema,
                IsBuiltIn = true
            };
        }
    }
}
