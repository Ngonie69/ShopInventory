// Keyboard Shortcuts Handler for ShopInventory
window.keyboardShortcuts = {
    dotNetRef: null,
    keySequence: [],
    sequenceTimeout: null,

    initialize: function (dotNetReference) {
        this.dotNetRef = dotNetReference;
        this.keySequence = [];

        document.addEventListener('keydown', this.handleKeyDown.bind(this));
    },

    handleKeyDown: function (e) {
        // Don't trigger shortcuts when typing in inputs
        const tagName = e.target.tagName.toLowerCase();
        const isEditable = e.target.isContentEditable;
        const isInput = tagName === 'input' || tagName === 'textarea' || tagName === 'select' || isEditable;

        // Allow Escape to always work
        if (e.key === 'Escape') {
            // Don't prevent default for escape in inputs
            if (!isInput) {
                this.invokeShortcut('escape');
            }
            return;
        }

        // Skip if in input field (except for special shortcuts)
        if (isInput) {
            // Allow Ctrl+K even in inputs
            if (e.ctrlKey && e.key.toLowerCase() === 'k') {
                e.preventDefault();
                this.invokeShortcut('search');
            }
            return;
        }

        // Ctrl + K - Global Search
        if (e.ctrlKey && e.key.toLowerCase() === 'k') {
            e.preventDefault();
            this.invokeShortcut('search');
            return;
        }

        // Ctrl + Shift + D - Toggle Dark Mode
        if (e.ctrlKey && e.shiftKey && e.key.toLowerCase() === 'd') {
            e.preventDefault();
            this.invokeShortcut('toggleTheme');
            return;
        }

        // ? - Show Help (Shift + /)
        if (e.key === '?') {
            e.preventDefault();
            this.invokeShortcut('help');
            return;
        }

        // F5 or Ctrl+R - Refresh
        if (e.key === 'F5' || (e.ctrlKey && e.key.toLowerCase() === 'r')) {
            // Allow default browser refresh
            return;
        }

        // Handle key sequences (G then H, G then I, etc.)
        this.handleKeySequence(e);
    },

    handleKeySequence: function (e) {
        // Clear previous sequence after timeout
        if (this.sequenceTimeout) {
            clearTimeout(this.sequenceTimeout);
        }

        this.keySequence.push(e.key.toLowerCase());

        // Keep only last 2 keys
        if (this.keySequence.length > 2) {
            this.keySequence.shift();
        }

        const sequence = this.keySequence.join('');

        // G then H - Go Home
        if (sequence === 'gh') {
            e.preventDefault();
            this.invokeShortcut('goHome');
            this.keySequence = [];
            return;
        }

        // G then I - Go to Invoices
        if (sequence === 'gi') {
            e.preventDefault();
            window.location.href = '/invoices';
            this.keySequence = [];
            return;
        }

        // G then P - Go to Products
        if (sequence === 'gp') {
            e.preventDefault();
            window.location.href = '/products';
            this.keySequence = [];
            return;
        }

        // G then R - Go to Reports
        if (sequence === 'gr') {
            e.preventDefault();
            window.location.href = '/reports';
            this.keySequence = [];
            return;
        }

        // N then I - New Invoice
        if (sequence === 'ni') {
            e.preventDefault();
            this.invokeShortcut('createInvoice');
            this.keySequence = [];
            return;
        }

        // Reset sequence after 1 second
        this.sequenceTimeout = setTimeout(() => {
            this.keySequence = [];
        }, 1000);
    },

    invokeShortcut: function (shortcut) {
        if (this.dotNetRef) {
            this.dotNetRef.invokeMethodAsync('HandleShortcut', shortcut);
        }
    },

    dispose: function () {
        document.removeEventListener('keydown', this.handleKeyDown);
        this.dotNetRef = null;
    }
};

window.dashboardSearch = {
    inputId: null,
    handler: null,

    init: function (inputId) {
        this.dispose();
        this.inputId = inputId;
        this.handler = function (event) {
            if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
                event.preventDefault();
                const input = document.getElementById(inputId);
                if (input) {
                    input.focus();
                    input.select();
                }
            }
        };
        document.addEventListener('keydown', this.handler);
    },

    dispose: function () {
        if (this.handler) {
            document.removeEventListener('keydown', this.handler);
        }
        this.handler = null;
        this.inputId = null;
    }
};

// The menu's "Find a page" box (NavFinder.razor). Works on the links NavMenu drew, so it can only
// find a page this user can open. State is held in data attributes: Blazor owns `class` and `hidden`
// on these elements and would write over either.
window.navFinder = {
    init: function (inputId, emptyId) {
        const input = document.getElementById(inputId);
        const empty = document.getElementById(emptyId);
        const menu = input && input.closest('.mud-drawer') && input.closest('.mud-drawer').querySelector('.nav-sidebar');
        if (!menu) {
            return;
        }

        const show = function (element, visible) {
            element.toggleAttribute('data-find-miss', !visible);
        };

        const run = function () {
            const words = input.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
            const finding = words.length > 0;
            menu.toggleAttribute('data-finding', finding);

            let hits = 0;
            menu.querySelectorAll('.nav-group-items').forEach(function (group) {
                const heading = document.getElementById(group.getAttribute('aria-labelledby'));
                const section = heading ? heading.textContent.toLowerCase() : '';
                let groupHits = 0;
                group.querySelectorAll('a.snav-link').forEach(function (link) {
                    const text = section + ' ' + link.textContent.toLowerCase();
                    const hit = words.every(function (word) { return text.includes(word); });
                    show(link, hit);
                    groupHits += hit ? 1 : 0;
                });
                if (heading) {
                    show(heading, groupHits > 0);
                }
                hits += groupHits;
            });
            if (empty) {
                empty.hidden = !finding || hits > 0;
            }
        };

        input.addEventListener('input', run);
        input.addEventListener('keydown', function (event) {
            if (event.key === 'Enter' && input.value.trim()) {
                const first = menu.querySelector('a.snav-link:not([data-find-miss])');
                if (first) {
                    first.click();
                }
            }
        });
        menu.addEventListener('click', function (event) {
            if (event.target.closest('a.snav-link') && input.value) {
                input.value = '';
                run();
            }
        });
    }
};

window.dashboardProfile = {
    detailsId: null,
    pointerHandler: null,
    keyHandler: null,

    init: function (detailsId) {
        this.dispose();
        this.detailsId = detailsId;
        this.pointerHandler = function (event) {
            const details = document.getElementById(detailsId);
            if (details && details.open && !details.contains(event.target)) {
                details.open = false;
            }
        };
        this.keyHandler = function (event) {
            if (event.key === 'Escape') {
                const details = document.getElementById(detailsId);
                if (details && details.open) {
                    details.open = false;
                    details.querySelector('summary')?.focus();
                }
            }
        };
        document.addEventListener('pointerdown', this.pointerHandler);
        document.addEventListener('keydown', this.keyHandler);
    },

    dispose: function () {
        if (this.pointerHandler) {
            document.removeEventListener('pointerdown', this.pointerHandler);
        }
        if (this.keyHandler) {
            document.removeEventListener('keydown', this.keyHandler);
        }
        this.detailsId = null;
        this.pointerHandler = null;
        this.keyHandler = null;
    }
};

// Theme management
window.themeManager = {
    isTransitioning: false,

    getPreferredTheme: function () {
        return window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches
            ? 'dark'
            : 'light';
    },

    setTheme: function (theme, animate = true) {
        const html = document.documentElement;
        const body = document.body;
        const page = document.querySelector('.page');

        // Enable smooth transitions (if animating and not initial load)
        if (animate && html.classList.contains('theme-ready')) {
            html.classList.add('theme-transitioning');
            this.isTransitioning = true;
        }

        // Set data attributes for Bootstrap/MudBlazor compatibility
        html.setAttribute('data-theme', theme);
        html.setAttribute('data-bs-theme', theme);

        // Apply theme class to html, body, and page element (for Blazor scoped CSS)
        html.classList.remove('light-theme', 'dark-theme');
        html.classList.add(theme + '-theme');
        body.classList.remove('light-theme', 'dark-theme');
        body.classList.add(theme + '-theme');

        // Also apply to .page element for Blazor component scoped CSS
        if (page) {
            page.classList.remove('light-theme', 'dark-theme');
            if (theme === 'dark') {
                page.classList.add('dark-theme');
            }
        }

        // Update color-scheme meta tag
        let metaColorScheme = document.querySelector('meta[name="color-scheme"]');
        if (!metaColorScheme) {
            metaColorScheme = document.createElement('meta');
            metaColorScheme.name = 'color-scheme';
            document.head.appendChild(metaColorScheme);
        }
        metaColorScheme.content = theme === 'dark' ? 'dark' : 'light';

        // Update theme-color meta tag for browser chrome
        let metaThemeColor = document.querySelector('meta[name="theme-color"]');
        if (!metaThemeColor) {
            metaThemeColor = document.createElement('meta');
            metaThemeColor.name = 'theme-color';
            document.head.appendChild(metaThemeColor);
        }
        metaThemeColor.content = theme === 'dark' ? '#071425' : '#F6F8FB';

        // Remove transition class after animation completes
        if (animate && this.isTransitioning) {
            setTimeout(() => {
                html.classList.remove('theme-transitioning');
                this.isTransitioning = false;
            }, 350);
        }

        // Mark theme as ready for future transitions
        if (!html.classList.contains('theme-ready')) {
            requestAnimationFrame(() => {
                html.classList.add('theme-ready');
            });
        }
    },

    getTheme: function () {
        return document.documentElement.getAttribute('data-theme') || 'light';
    },

    // Initialize theme without animation (for page load)
    initTheme: function (theme) {
        this.setTheme(theme, false);
    }
};

window.shopInventory = window.shopInventory || {};

// Stops a textarea inserting a newline when Enter is pressed on its own, so a
// composer can treat Enter as "send" and Shift+Enter as "new line". Blazor's
// own @onkeydown does the sending; it cannot cancel the default action itself,
// because :preventDefault is fixed at render time and would suppress every key.
// Idempotent: the dataset flag keeps repeat calls from stacking listeners.
window.shopInventory.suppressEnterNewline = function (elementId) {
    const element = document.getElementById(elementId);
    if (!element || element.dataset.enterSuppressed === 'true') {
        return;
    }

    element.dataset.enterSuppressed = 'true';
    element.addEventListener('keydown', function (event) {
        // isComposing guards IME input, where Enter commits the candidate.
        if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
            event.preventDefault();
        }
    });
};

// Pins a scrolling list to its newest entry — used by the WhatsApp console so a
// conversation opens on its latest message rather than its oldest.
window.shopInventory.scrollToBottom = function (elementId) {
    const element = document.getElementById(elementId);
    if (element) {
        element.scrollTop = element.scrollHeight;
    }
};

// Brings a section into view — used by a report's "Show" links, which open a
// tab further down the page. A no-op when the element is not rendered.
window.shopInventory.scrollIntoView = function (elementId) {
    const element = document.getElementById(elementId);
    if (element) {
        element.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
};

// Brings an element into view unless its top is already in the upper part of the screen: a
// detail panel kept beside its list is left alone, one stacked under the list on a narrow
// screen is scrolled to. A no-op when the element is not rendered.
window.shopInventory.scrollIntoViewIfAway = function (elementId) {
    const element = document.getElementById(elementId);
    if (!element) {
        return;
    }
    const top = element.getBoundingClientRect().top;
    if (top < 0 || top > window.innerHeight * 0.6) {
        element.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
};

window.shopInventory.formatUtcForBrowserLocalDisplay = function (utcIsoString) {
    if (!utcIsoString) {
        return null;
    }

    const date = new Date(utcIsoString);
    if (Number.isNaN(date.getTime())) {
        return null;
    }

    const formatter = new Intl.DateTimeFormat(undefined, {
        day: '2-digit',
        month: 'short',
        year: 'numeric',
        hour: '2-digit',
        minute: '2-digit',
        hour12: false,
        timeZoneName: 'short'
    });

    const parts = formatter.formatToParts(date);
    const day = parts.find(part => part.type === 'day')?.value;
    const month = parts.find(part => part.type === 'month')?.value;
    const year = parts.find(part => part.type === 'year')?.value;
    const hour = parts.find(part => part.type === 'hour')?.value;
    const minute = parts.find(part => part.type === 'minute')?.value;
    const timeZoneName = parts.find(part => part.type === 'timeZoneName')?.value;

    if (!day || !month || !year || !hour || !minute) {
        return formatter.format(date);
    }

    return `${day} ${month} ${year} ${hour}:${minute}${timeZoneName ? ` ${timeZoneName}` : ''}`;
};

// File Download Handler - supports both signatures
window.downloadFile = function (fileName, contentTypeOrBase64, base64Content) {
    let base64Data, contentType;

    // Check if called with 2 parameters (fileName, base64) or 3 parameters (fileName, contentType, base64)
    if (arguments.length === 2) {
        base64Data = contentTypeOrBase64;
        // Auto-detect content type based on file extension
        if (fileName.endsWith('.xlsx')) {
            contentType = 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet';
        } else if (fileName.endsWith('.pdf')) {
            contentType = 'application/pdf';
        } else if (fileName.endsWith('.csv')) {
            contentType = 'text/csv';
        } else {
            contentType = 'application/octet-stream';
        }
    } else {
        contentType = contentTypeOrBase64;
        base64Data = base64Content;
    }

    // Decode base64 and create blob
    const binaryString = atob(base64Data);
    const byteArray = new Uint8Array(binaryString.length);
    for (let i = 0; i < binaryString.length; i++) {
        byteArray[i] = binaryString.charCodeAt(i);
    }

    const blob = new Blob([byteArray], { type: contentType });
    const url = window.URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.setAttribute('download', fileName);
    document.body.appendChild(link);
    link.click();
    link.parentNode.removeChild(link);
    window.URL.revokeObjectURL(url);
};

function getFileNameFromDisposition(disposition, fallbackFileName) {
    if (!disposition) {
        return fallbackFileName || 'download';
    }

    const utf8Match = disposition.match(/filename\*=UTF-8''([^;]+)/i);
    if (utf8Match?.[1]) {
        return decodeURIComponent(utf8Match[1].replace(/"/g, '').trim());
    }

    const fileNameMatch = disposition.match(/filename="?([^";]+)"?/i);
    return fileNameMatch?.[1]?.trim() || fallbackFileName || 'download';
}

// Every message thrown from here is one we wrote, because the page shows it to the person who
// clicked: Blazor hands the .NET side `${error.message}\n${error.stack}`, so the first line is what
// lands on the snackbar. A raw "TypeError: Failed to fetch" is not an explanation.
async function getDownloadFailureMessage(response) {
    let body = '';
    try {
        body = await response.text();
    } catch {
        body = '';
    }

    const trimmed = body.trim();
    if (trimmed) {
        try {
            const problem = JSON.parse(trimmed);
            const detail = problem?.detail || problem?.title || problem?.message;
            if (typeof detail === 'string' && detail.trim()) {
                return detail.trim();
            }
        } catch {
            // Not JSON: a short plain-text body is still the server explaining itself, but an HTML
            // error page is chrome, not a message.
            if (trimmed.length <= 400 && !trimmed.startsWith('<')) {
                return trimmed;
            }
        }
    }

    if (response.status === 401) {
        return 'Your session has expired. Please sign in again.';
    }

    if (response.status === 403) {
        return 'You do not have permission to open this file.';
    }

    return `The server refused the download (status ${response.status}).`;
}

// The browser's session cookie signs the request in. No script here ever holds a token.
async function fetchAuthenticatedBlob(url, fallbackFileName) {
    let response;
    try {
        response = await fetch(url, {
            method: 'GET',
            credentials: 'same-origin'
        });
    } catch {
        throw new Error('The server could not be reached. Check your connection and try again.');
    }

    if (!response.ok) {
        throw new Error(await getDownloadFailureMessage(response));
    }

    return {
        blob: await response.blob(),
        fileName: getFileNameFromDisposition(response.headers.get('Content-Disposition'), fallbackFileName)
    };
}

window.downloadAuthenticatedFile = async function (url, fallbackFileName) {
    const result = await fetchAuthenticatedBlob(url, fallbackFileName);
    const objectUrl = URL.createObjectURL(result.blob);
    const link = document.createElement('a');
    link.href = objectUrl;
    link.download = result.fileName || fallbackFileName || 'download';
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
    setTimeout(function () { URL.revokeObjectURL(objectUrl); }, 5000);
};

window.createAuthenticatedObjectUrl = async function (url) {
    const result = await fetchAuthenticatedBlob(url);
    return URL.createObjectURL(result.blob);
};

window.createObjectUrlFromBase64 = function (contentType, base64Content) {
    const binaryString = atob(base64Content);
    const byteArray = new Uint8Array(binaryString.length);
    for (let i = 0; i < binaryString.length; i++) {
        byteArray[i] = binaryString.charCodeAt(i);
    }

    const blob = new Blob([byteArray], { type: contentType || 'application/octet-stream' });
    return URL.createObjectURL(blob);
};

window.revokeObjectUrl = function (url) {
    if (url && url.startsWith('blob:')) {
        URL.revokeObjectURL(url);
    }
};

// Print HTML content using a hidden iframe (avoids popup blocker issues in Blazor Server)
window.printReportHtml = function (htmlContent) {
    var iframe = document.getElementById('_reportPrintFrame');
    if (!iframe) {
        iframe = document.createElement('iframe');
        iframe.id = '_reportPrintFrame';
        iframe.style.position = 'fixed';
        iframe.style.right = '0';
        iframe.style.bottom = '0';
        iframe.style.width = '0';
        iframe.style.height = '0';
        iframe.style.border = 'none';
        document.body.appendChild(iframe);
    }
    var doc = iframe.contentDocument || iframe.contentWindow.document;
    doc.open();
    doc.write(htmlContent);
    doc.close();
    // Wait for content to render, then print
    setTimeout(function () {
        iframe.contentWindow.focus();
        iframe.contentWindow.print();
    }, 300);
};

// Print a PDF from base64-encoded bytes using an embedded iframe.
// This hands off to the browser's own print dialog, which is the only thing that can choose a
// printer or a copy count from a web page. We therefore call print() exactly once: an earlier
// version looped it `copies` times, which stacked that many modal dialogs on the cashier instead
// of producing that many copies. Copies are set by the operator in the dialog.
window.printPdfFromBase64 = function (base64Data) {
    const binaryString = atob(base64Data);
    const byteArray = new Uint8Array(binaryString.length);
    for (let i = 0; i < binaryString.length; i++) {
        byteArray[i] = binaryString.charCodeAt(i);
    }

    const blob = new Blob([byteArray], { type: 'application/pdf' });
    const url = URL.createObjectURL(blob);

    // Use a hidden iframe for printing – avoids popup blockers
    let iframe = document.getElementById('_pdfPrintFrame');
    if (!iframe) {
        iframe = document.createElement('iframe');
        iframe.id = '_pdfPrintFrame';
        iframe.style.position = 'fixed';
        iframe.style.right = '0';
        iframe.style.bottom = '0';
        iframe.style.width = '0';
        iframe.style.height = '0';
        iframe.style.border = 'none';
        document.body.appendChild(iframe);
    }

    iframe.src = url;

    iframe.onload = function () {
        try {
            // Small delay to ensure PDF is fully rendered
            setTimeout(function () {
                iframe.contentWindow.focus();
                iframe.contentWindow.print();
                // Clean up blob URL after a delay
                setTimeout(function () { URL.revokeObjectURL(url); }, 60000);
            }, 500);
        } catch (e) {
            // Fallback: open in new tab if iframe print fails (e.g. cross-origin)
            window.open(url, '_blank');
        }
    };
};

// Download a PDF file from base64-encoded bytes
window.downloadPdfFromBase64 = function (base64Data, fileName) {
    const binaryString = atob(base64Data);
    const byteArray = new Uint8Array(binaryString.length);
    for (let i = 0; i < binaryString.length; i++) {
        byteArray[i] = binaryString.charCodeAt(i);
    }

    const blob = new Blob([byteArray], { type: 'application/pdf' });
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = fileName || 'invoice.pdf';
    document.body.appendChild(a);
    a.click();
    document.body.removeChild(a);
    setTimeout(function () { URL.revokeObjectURL(url); }, 5000);
};

// The browser's sessions. The tokens are on the server and the cookies cannot be read from here: this
// only passes on the ticket that has a cookie set, and clears away what older versions kept.
// See BrowserSessionStore.
window.browserSession = (function () {
    // By BrowserSessionKind: staff, then customer.
    const oldKeys = [
        ['authToken', 'refreshToken', 'tokenExpiresAt', 'userInfo', 'passwordStanding'],
        ['customerToken', 'customerRefreshToken', 'customerInfo']
    ];

    async function post(path, body) {
        try {
            const response = await fetch(path, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(body),
                credentials: 'same-origin'
            });
            return response.ok;
        } catch {
            return false;
        }
    }

    function readKey(key) {
        const value = localStorage.getItem(key);
        try {
            const parsed = JSON.parse(value);
            return typeof parsed === 'string' ? parsed : null;
        } catch {
            return value;
        }
    }

    return {
        open: (ticket) => post('/session/open', { ticket }),
        close: (kind) => post('/session/close', { kind }),
        readOld: (kind) => ({ accessToken: readKey(oldKeys[kind][0]), refreshToken: readKey(oldKeys[kind][1]) }),
        forgetOld: (kind) => oldKeys[kind].forEach((key) => localStorage.removeItem(key))
    };
})();

window.getUserAgent = () => navigator.userAgent;

window.scrollToEnd = function (selector) {
    const element = document.querySelector(selector);
    if (element) element.scrollTo(0, element.scrollHeight);
};

// What an on… attribute would do, for markup the Content-Security-Policy allows none on.
// A search box inside a form: Enter picks the highlighted row, and must not submit the form.
document.addEventListener('keydown', (event) => {
    if (event.key === 'Enter' && event.target instanceof Element && event.target.matches('[data-enter-stays]')) {
        event.preventDefault();
    }
});

// A picture that may be missing leaves no broken-image mark. Load errors do not bubble, hence the capture.
document.addEventListener('error', (event) => {
    if (event.target instanceof Element && event.target.matches('img[data-hide-if-missing]')) {
        event.target.style.display = 'none';
    }
}, true);
