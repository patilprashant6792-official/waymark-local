// Small helpers the admin pages call through IJSRuntime. Nothing here talks to the network.
window.waymark = {
    // The content is text, or bytes (a byte[] from C# arrives here as a Uint8Array).
    download: function (fileName, content, contentType) {
        const blob = new Blob([content], { type: contentType || 'application/json' });
        const url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = fileName;
        document.body.appendChild(link);
        link.click();
        link.remove();
        URL.revokeObjectURL(url);
    },
    focusById: function (id) {
        const element = document.getElementById(id);
        if (element) {
            element.focus();
        }
    },
    copy: async function (text) {
        await navigator.clipboard.writeText(text);
    },
    // A text field is found by its data-wm-field: MudBlazor gives its inputs ids of their own.
    field: function (name) {
        return document.querySelector('textarea[data-wm-field="' + name + '"], input[data-wm-field="' + name + '"]');
    },
    // What the field shows now, which can be newer than what the server last heard; null when it is not on the page.
    fieldText: function (name) {
        const field = this.field(name);
        return field ? field.value : null;
    },
    // After the next frame, because the page may still be drawing the field or its new text.
    focusField: function (name) {
        requestAnimationFrame(() => requestAnimationFrame(() => {
            const field = this.field(name);
            if (field) {
                field.focus();
                field.setSelectionRange(field.value.length, field.value.length);
            }
        }));
    },
    // Brings the part of a page a link names to the top, once the page has settled.
    reveal: function (id) {
        requestAnimationFrame(() => requestAnimationFrame(() => {
            const part = document.getElementById(id);
            if (part) {
                part.scrollIntoView({ block: 'start' });
            }
        }));
    },
    toggleShortcuts: function () {
        const panel = document.getElementById('wm-shortcuts');
        if (panel) {
            panel.hidden = !panel.hidden;
            if (!panel.hidden) {
                panel.focus();
            }
        }
    },
    // Brings a card's list back to its top, and the card into view, so a call that waits for the owner is seen wherever they had scrolled.
    // Smooth unless the owner asked for less motion.
    toTop: function (id) {
        const card = document.getElementById(id);
        if (!card) {
            return;
        }
        const behavior = window.matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth';
        const list = card.querySelector('.wm-seq-inner');
        if (list) {
            list.scrollTo({ top: 0, behavior: behavior });
        }
        card.scrollIntoView({ block: 'nearest', behavior: behavior });
    },
    // Marks the page root with the theme ('dark' or 'light') so CSS can follow it where the MudBlazor palette cannot (scrollbars, native controls).
    setTheme: function (theme) {
        document.documentElement.dataset.theme = theme === 'light' ? 'light' : 'dark';
    }
};

// Apply the saved theme at once, before Blazor starts, so scrollbars do not flash light. Dark is the default, as in MainLayout.
window.waymark.applySavedTheme = function () {
    try {
        window.waymark.setTheme(localStorage.getItem('wm-theme'));
    } catch {
        window.waymark.setTheme('dark');
    }
};
window.waymark.applySavedTheme();
// A redirect makes Blazor fetch the page again and merge it into this one, which takes away what is not in the page's own markup: the theme mark too.
document.addEventListener('DOMContentLoaded', function () {
    if (window.Blazor && window.Blazor.addEventListener) {
        window.Blazor.addEventListener('enhancedload', window.waymark.applySavedTheme);
    }
});

// A message box where Enter sends (data-wm-enter="send"): the page hears only the Enter that means it, and that one adds no new line. Shift and Enter
// starts a new line, and an Enter that picks a word in an input method (Japanese, Chinese) belongs to that window. On the window and before
// anything else hears it, because the page itself cannot tell these apart in time.
window.addEventListener('keydown', function (event) {
    if (event.key !== 'Enter' || !event.target.matches || !event.target.matches('textarea[data-wm-enter="send"]')) {
        return;
    }
    if (event.isComposing || event.keyCode === 229 || event.shiftKey || event.altKey) {
        event.stopPropagation();
        return;
    }
    event.preventDefault();
    if (event.repeat) {
        event.stopPropagation();
    }
}, true);

// The live console follows new output while the reader is at the bottom and stays put once they scroll up to read.
window.wmConsole = {
    states: new WeakMap(),
    state: function (element) {
        let state = this.states.get(element);
        if (!state) {
            state = { stuck: true, index: -1 };
            element.addEventListener('scroll', function () {
                state.stuck = element.scrollHeight - element.scrollTop - element.clientHeight < 40;
            }, { passive: true });
            // Changing the content (old lines dropped at the top, new ones added at the bottom) fires a scroll event of its own.
            // That event must not mark the reader as scrolled up, so while stuck we re-pin to the bottom as soon as the DOM changes.
            new MutationObserver(function () {
                if (state.stuck) {
                    element.scrollTop = element.scrollHeight;
                }
            }).observe(element, { childList: true, subtree: true });
            this.states.set(element, state);
        }
        return state;
    },
    follow: function (id, force) {
        const element = document.getElementById(id);
        if (!element) {
            return;
        }
        const state = this.state(element);
        if (force || state.stuck) {
            element.scrollTop = element.scrollHeight;
            state.stuck = true;
        }
    },
    // A list drawn newest first (the Audit page's Live tab) starts from its top again, for example after another tab was chosen.
    top: function (id) {
        const element = document.getElementById(id);
        if (element) {
            element.scrollTop = 0;
        }
    },
    // Marks the lines of the output that match and moves to the next or previous one. mode is 'text' (the query) or 'error'
    // (a heuristic: error-like words or red text). step is 1, -1, or 0 to only refresh the marks. Returns how many lines matched.
    find: function (id, query, mode, step, reset) {
        const element = document.getElementById(id);
        if (!element) {
            return { count: 0, index: -1 };
        }
        const state = this.state(element);
        const needle = (query || '').toLowerCase();
        const errorWords = /\b(error|errors|failed|failure|exception|fatal)\b/i;
        const noErrors = /\b0 error/i;
        const hits = [];
        element.querySelectorAll('.wm-term-line').forEach(function (line) {
            line.classList.remove('hit', 'current');
            const text = line.textContent || '';
            const isHit = mode === 'error'
                ? (errorWords.test(text) && !noErrors.test(text)) || line.querySelector('.fg1, .fg9') !== null
                : needle.length > 0 && text.toLowerCase().includes(needle);
            if (isHit) {
                line.classList.add('hit');
                hits.push(line);
            }
        });
        if (reset) {
            state.index = -1;
        }
        if (hits.length === 0) {
            state.index = -1;
            return { count: 0, index: -1 };
        }
        if (step !== 0) {
            state.index = state.index < 0
                ? (step > 0 ? 0 : hits.length - 1)
                : (state.index + step + hits.length) % hits.length;
        } else if (state.index >= hits.length) {
            state.index = hits.length - 1;
        }
        if (state.index >= 0) {
            const current = hits[state.index];
            current.classList.add('current');
            if (step !== 0) {
                element.scrollTop = Math.max(0, current.offsetTop - element.clientHeight / 2);
                state.stuck = false;
            }
        }
        return { count: hits.length, index: state.index };
    },
    clearFind: function (id) {
        const element = document.getElementById(id);
        if (!element) {
            return;
        }
        element.querySelectorAll('.wm-term-line.hit, .wm-term-line.current').forEach(function (line) {
            line.classList.remove('hit', 'current');
        });
        this.state(element).index = -1;
    },
    // A remembered view preference. Returns the saved value; saves first when a value is given. Storage can be blocked, so it never throws.
    pref: function (key, value) {
        try {
            if (value !== null && value !== undefined) {
                window.localStorage.setItem('wm-pref-' + key, value);
            }
            return window.localStorage.getItem('wm-pref-' + key);
        } catch (error) {
            return null;
        }
    }
};

// The trail of the Agents page. The owner's place moves only once the sign at its end has been on screen for a moment, in a tab they look at: a page
// opened by mistake, or left open behind others all night, moves nothing.
window.wmTrail = {
    seenAfter: 1200,
    stop: null,
    watchEnd: function (id, page, number) {
        if (this.stop) {
            this.stop();
            this.stop = null;
        }
        const end = id && document.getElementById(id);
        if (!end) {
            return;
        }
        let inView = false;
        let timer = 0;
        const judge = () => {
            clearTimeout(timer);
            if (inView && document.visibilityState === 'visible') {
                timer = setTimeout(() => {
                    this.stop();
                    this.stop = null;
                    // The page can be gone by now; then there is no place to move.
                    page.invokeMethodAsync('EndSeenAsync', number).catch(() => { });
                }, this.seenAfter);
            }
        };
        const observer = new IntersectionObserver(entries => {
            inView = entries[entries.length - 1].isIntersecting;
            judge();
        });
        this.stop = () => {
            clearTimeout(timer);
            observer.disconnect();
            document.removeEventListener('visibilitychange', judge);
        };
        observer.observe(end);
        document.addEventListener('visibilitychange', judge);
    },
    // Brings the chosen run of a strip into view, sideways only: the page itself stays where it is.
    showRun: function (id) {
        const strip = document.querySelector('#' + id + ' .wm-run-strip');
        const run = strip && strip.querySelector('[aria-current="page"]');
        if (run) {
            strip.scrollLeft = run.offsetLeft - strip.offsetLeft - (strip.clientWidth - run.offsetWidth) / 2;
        }
    },
    openBell: function () {
        const bell = document.getElementById('wm-approvals-bell');
        if (bell && !document.getElementById('wm-appr-tray')) {
            bell.click();
        }
    }
};

// An agent's chat: it follows new lines while the reader is at the bottom, and leaves them where they are once they scroll up or open a call.
window.wmChat = {
    stuck: new WeakMap(),
    watch: function (element) {
        if (this.stuck.has(element)) {
            return;
        }
        const stuck = this.stuck;
        stuck.set(element, true);
        element.addEventListener('scroll', function () {
            // Hidden (the agent's settings are shown), it has no height to judge by.
            if (element.clientHeight > 0) {
                stuck.set(element, element.scrollHeight - element.scrollTop - element.clientHeight < 60);
            }
        }, { passive: true });
        // Shown again, or resized by the box under it: a reader who was at the bottom stays there.
        new ResizeObserver(function () {
            if (stuck.get(element) && element.clientHeight > 0) {
                element.scrollTop = element.scrollHeight;
            }
        }).observe(element);
        element.addEventListener('click', function (event) {
            if (event.target.closest('[aria-expanded], .wm-seq-hit')) {
                stuck.set(element, false);
            }
        });
    },
    follow: function (id, force) {
        const element = document.getElementById(id);
        if (!element) {
            return;
        }
        this.watch(element);
        if (force || this.stuck.get(element)) {
            element.scrollTop = element.scrollHeight;
            this.stuck.set(element, true);
        }
    },
    // Brings one turn to the top of the chat, for a link to that turn.
    show: function (id, turnId) {
        const element = document.getElementById(id);
        const turn = document.getElementById(turnId);
        if (!element || !turn) {
            return;
        }
        this.watch(element);
        this.stuck.set(element, false);
        element.scrollTop += turn.getBoundingClientRect().top - element.getBoundingClientRect().top - 12;
    }
};
// The Ctrl+K palette: the component registers itself here, and the shortcut asks it to open or close. While it is open, Tab stays in its search box.
window.wmPalette = {
    handler: null,
    register: function (reference) {
        this.unregister();
        this.handler = function (event) {
            if ((event.ctrlKey || event.metaKey) && !event.altKey && (event.key || '').toLowerCase() === 'k') {
                event.preventDefault();
                reference.invokeMethodAsync('ToggleAsync');
            } else if (event.key === 'Tab') {
                const input = document.getElementById('wm-palette-input');
                if (input) {
                    event.preventDefault();
                    input.focus();
                }
            }
        };
        document.addEventListener('keydown', this.handler);
    },
    unregister: function () {
        if (this.handler) {
            document.removeEventListener('keydown', this.handler);
            this.handler = null;
        }
    }
};

// Arrow keys inside a segmented control or a row of tabs: they move the focus to the next one that can be used, around the ends. Only Space, Enter
// or a click chooses, so passing "Run at once" on the way to another choice changes nothing.
document.addEventListener('keydown', function (event) {
    const step = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1 }[event.key];
    if (!step || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey || !event.target.closest) {
        return;
    }
    const current = event.target.closest('[role="radio"], [role="tab"]');
    const group = current && current.closest(current.getAttribute('role') === 'tab' ? '[role="tablist"]' : '[role="radiogroup"]');
    if (!group) {
        return;
    }
    const items = Array.from(group.querySelectorAll('[role="' + current.getAttribute('role') + '"]')).filter(function (item) { return !item.disabled; });
    const at = items.indexOf(current);
    if (at >= 0 && items.length > 1) {
        event.preventDefault();
        items[(at + step + items.length) % items.length].focus();
    }
});
(function () {
    const isTyping = function (target) {
        if (!target) {
            return false;
        }
        const tag = (target.tagName || '').toLowerCase();
        return tag === 'input' || tag === 'textarea' || tag === 'select' || target.isContentEditable;
    };

    document.addEventListener('keydown', function (event) {
        // While a dialog is open its keys are its own: a letter typed before its field has the cursor must not act on the page behind it.
        if (event.ctrlKey || event.metaKey || event.altKey || isTyping(event.target) || document.querySelector('.mud-dialog')) {
            return;
        }

        if (event.key === '/') {
            const search = ['audit-search', 'tools-search', 'agents-search', 'wm-term-search', 'wm-live-search']
                .map(function (id) { return document.getElementById(id); })
                .find(function (element) { return element !== null; });
            if (search) {
                event.preventDefault();
                search.focus();
            }
        } else if (event.key === 'n' || event.key === 'N' || event.key === 'e' || event.key === 'w') {
            const id = event.key === 'n' ? 'wm-term-next' : event.key === 'N' ? 'wm-term-prev' : event.key === 'e' ? 'wm-term-error' : 'wm-term-wrap';
            // On a page without a console, w opens or closes the news of the wall.
            const button = document.getElementById(id) || (event.key === 'w' ? document.getElementById('wm-wall-bell') : null);
            if (button && !button.disabled) {
                event.preventDefault();
                button.click();
            }
        } else if (event.key === '[') {
            const toggle = document.getElementById('wm-nav-toggle');
            if (toggle && toggle.offsetParent !== null) {
                event.preventDefault();
                toggle.click();
            }
        } else if (event.key === 'a' || event.key === 'A') {
            // The approvals bell is in the header of every page; its own click opens or closes the tray.
            const bell = document.getElementById('wm-approvals-bell');
            if (bell) {
                event.preventDefault();
                bell.click();
            }
        } else if (event.key === 'b' || event.key === 'B') {
            // On Home and on Base camp: the other one of the two.
            const other = document.getElementById('wm-watch-other');
            if (other) {
                event.preventDefault();
                other.click();
            }
        } else if (event.key === '?') {
            const panel = document.getElementById('wm-shortcuts');
            if (panel) {
                event.preventDefault();
                panel.hidden = !panel.hidden;
                if (!panel.hidden) {
                    panel.focus();
                }
            }
        } else if (event.key === 'Escape') {
            const panel = document.getElementById('wm-shortcuts');
            if (panel && !panel.hidden) {
                panel.hidden = true;
            } else if (document.getElementById('wm-appr-tray')) {
                // The one place Esc closes the approvals tray, wherever focus is, so two handlers never race to toggle it.
                const bell = document.getElementById('wm-approvals-bell');
                if (bell) {
                    event.preventDefault();
                    bell.click();
                    bell.focus();
                }
            }
            } else if (document.getElementById('wm-wall-tray')) {
                const bell = document.getElementById('wm-wall-bell');
                if (bell) {
                    event.preventDefault();
                    bell.click();
                    bell.focus();
                }
        }
    });
})();

// The tab title says when something waits for the owner, so a pairing or a command that needs a decision is noticed from another tab.
// The page's own title is kept and put back when nothing waits. A dot is drawn on the tab icon too. Nothing here talks to the network.
window.wmAlert = (function () {
    let count = 0;
    let baseTitle = null;
    let lastTitle = null;
    let watching = false;
    let originalIcon = null;
    let originalType = null;

    function drawIcon() {
        try {
            const link = document.querySelector('link[rel~="icon"]');
            if (!link) {
                return;
            }
            if (originalIcon === null) {
                originalIcon = link.href;
                originalType = link.type;
            }
            if (count === 0) {
                if (link.href !== originalIcon) {
                    link.href = originalIcon;
                    link.type = originalType;
                }
                return;
            }
            const image = new Image();
            image.onload = function () {
                if (count === 0) {
                    return;
                }
                const canvas = document.createElement('canvas');
                canvas.width = 32;
                canvas.height = 32;
                const context = canvas.getContext('2d');
                context.drawImage(image, 0, 0, 32, 32);
                context.beginPath();
                context.arc(23, 9, 8, 0, Math.PI * 2);
                context.fillStyle = '#f5a524';
                context.fill();
                context.lineWidth = 2;
                context.strokeStyle = '#14171C';
                context.stroke();
                link.type = 'image/png';
                link.href = canvas.toDataURL('image/png');
            };
            image.src = originalIcon;
        } catch (error) {
            // The icon is a nicety; the title still says it.
        }
    }

    function render() {
        const wanted = count > 0 ? '(' + count + ') Approval needed - ' + baseTitle : baseTitle;
        lastTitle = wanted;
        if (document.title !== wanted) {
            document.title = wanted;
        }
        drawIcon();
    }

    // The page sets its own title when it starts and when the owner moves to another page. That title is the one to restore.
    // The whole head is watched, because the title element may not exist yet when the first count arrives.
    function watch() {
        if (watching || !document.head) {
            return;
        }
        watching = true;
        new MutationObserver(function () {
            if (document.title === lastTitle) {
                return;
            }
            baseTitle = document.title;
            render();
        }).observe(document.head, { childList: true, characterData: true, subtree: true });
    }

    return {
        set: function (next) {
            count = Math.max(0, Math.floor(Number(next)) || 0);
            if (baseTitle === null || document.title !== lastTitle) {
                baseTitle = document.title;
            }
            watch();
            render();
        }
    };
})();
