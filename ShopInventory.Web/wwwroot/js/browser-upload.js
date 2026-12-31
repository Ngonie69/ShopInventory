// The browser's half of UploadInput.razor: tells the page which files were chosen, and posts each one when the
// page asks for it. The page's live connection carries neither the files nor anything that is lost if it drops.
window.browserUpload = (function () {
    const inputs = new Map();
    const uploads = new Map();

    function wait(milliseconds) {
        return new Promise(function (resolve) { setTimeout(resolve, milliseconds); });
    }

    function attach(key, element, page) {
        if (inputs.has(key)) return;

        const input = { files: new Map(), lastFile: 0, choice: 0, told: Promise.resolve() };
        inputs.set(key, input);
        // So that choosing the same file again counts as a change.
        element.addEventListener('click', function () { element.value = ''; });
        element.addEventListener('change', function () { choose(key, input, Array.from(element.files), page); });
        // For the page's stylesheet: a file is held over the input.
        element.addEventListener('dragenter', function () { element.setAttribute('data-over', ''); });
        ['dragleave', 'drop'].forEach(function (type) {
            element.addEventListener(type, function () { element.removeAttribute('data-over'); });
        });
    }

    // A file let go beside the input it was meant for would open in place of the page, and lose what is on it.
    window.addEventListener('dragover', function (event) {
        const isFile = event.dataTransfer && Array.from(event.dataTransfer.types).includes('Files');
        if (isFile && !event.defaultPrevented && !event.target.closest?.('input[type="file"]')) {
            event.preventDefault();
            event.dataTransfer.dropEffect = 'none';
        }
    });

    // A page may add each choice to the ones before it: photos are taken one at a time. So what was chosen before
    // can still be sent, and a choice made while the page has yet to hear of the last one waits its turn.
    function choose(key, input, files, page) {
        const chosen = files.map(function (file) { return { id: ++input.lastFile, file: file }; });
        const choice = ++input.choice;
        chosen.forEach(function (entry) { input.files.set(entry.id, entry.file); });
        input.told = input.told.then(function () { return tellPage(key, input, choice, chosen, page); });
    }

    // The camera or the gallery puts the page in the background, where a phone may drop its connection, so the
    // choice is often made while the page cannot be told. It is told again until it answers.
    async function tellPage(key, input, choice, chosen, page) {
        const details = chosen.map(function (entry) {
            return {
                id: entry.id,
                name: entry.file.name,
                lastModified: entry.file.lastModified,
                size: entry.file.size,
                contentType: entry.file.type
            };
        });

        async function tell() {
            try {
                await page.invokeMethodAsync('FilesChosen', choice, details);
                return true;
            } catch {
                return false;
            }
        }

        while (inputs.get(key) === input) {
            // While the connection is down the call may never settle, one way or the other.
            if (await Promise.race([tell(), wait(1500)])) return;
            await wait(250);
        }
    }

    // Answers with how the upload stands. BrowserUploads.cs asks every few seconds until it has the file.
    function send(key, fileId, ticket, restart) {
        let upload = uploads.get(ticket);
        if (!upload) {
            const file = inputs.get(key)?.files.get(fileId);
            if (!file) return 'missing';

            const started = { state: 'sending', body: null, request: null };
            uploads.set(ticket, started);
            // Read whole first, so that sending it again needs nothing more from the gallery or cloud drive.
            file.arrayBuffer().then(
                function (body) { started.body = body; post(ticket, started); },
                function () { started.state = 'unreadable'; });
            upload = started;
        } else if (upload.state === 'sending' && upload.body && (restart || !upload.request)) {
            upload.request?.abort();
            post(ticket, upload);
        }

        return upload.state;
    }

    async function post(ticket, upload) {
        const request = new AbortController();
        upload.request = request;
        try {
            const response = await fetch('/upload/' + ticket, {
                method: 'POST',
                headers: { 'Content-Type': 'application/octet-stream' },
                body: upload.body,
                signal: request.signal
            });
            if (response.ok) {
                upload.state = 'sent';
                upload.body = null;
            } else if (response.status === 404) {
                upload.state = 'gone';
            }
        } catch {
            // The link dropped. The page asks again.
        }

        if (upload.request === request) upload.request = null;
    }

    function forget(ticket) {
        uploads.delete(ticket);
    }

    function release(key) {
        inputs.delete(key);
    }

    return { attach: attach, send: send, forget: forget, release: release };
})();
