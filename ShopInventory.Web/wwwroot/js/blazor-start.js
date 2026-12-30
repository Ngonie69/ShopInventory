// Starts Blazor and takes the loading screen away once the app has drawn something.
(function () {
    // Blazor.start() resolves before it has connected, so it cannot say when to take the screen away.
    // The app draws between the loading screen and the reconnect dialog; see App.razor.
    function hasDrawn(loader) {
        var app = document.createRange();
        app.setStartAfter(loader);
        app.setEndBefore(document.getElementById('components-reconnect-modal'));
        return app.getBoundingClientRect().height > 0;
    }

    function hideOnceDrawn() {
        var loader = document.getElementById('blazor-loading');
        var watcher = new MutationObserver(function () {
            if (!hasDrawn(loader)) return;
            watcher.disconnect();
            loader.style.display = 'none';
        });
        watcher.observe(document.body, { childList: true, subtree: true });
    }

    function offerRetry(message) {
        var loader = document.getElementById('blazor-loading');
        if (!loader || loader.style.display === 'none') return;

        loader.innerHTML = '<div style="text-align:center;color:#f5f5f5;font-family:Segoe UI,sans-serif;">'
            + '<p style="font-size:1.1rem;margin:0 0 1rem;"></p>'
            + '<button type="button" style="padding:0.5rem 1.5rem;background:#3b82f6;color:#fff;border:none;border-radius:6px;cursor:pointer;font-size:0.95rem;">Retry</button>'
            + '</div>';
        loader.querySelector('p').textContent = message;
        loader.querySelector('button').addEventListener('click', function () { location.reload(); });
    }

    hideOnceDrawn();
    var slow = setTimeout(function () { offerRetry('Connection is taking longer than expected.'); }, 20000);

    // Enhanced navigation is off. A page that changed its own address before the router was ready had
    // the document fetched again and merged over the one on screen, which put the loading screen back.
    // The router is interactive on every page, so nothing here needs it.
    new Promise(function (resolve) {
        resolve(Blazor.start({ ssr: { disableDomPreservation: true } }));
    }).catch(function () {
        clearTimeout(slow);
        offerRetry('Failed to connect to the server.');
    });

    if ('serviceWorker' in navigator) {
        window.addEventListener('load', function () {
            navigator.serviceWorker.register('/service-worker.js')
                .then(function (registration) { console.log('ServiceWorker registered: ', registration.scope); })
                .catch(function (error) { console.log('ServiceWorker registration failed: ', error); });
        });
    }
})();
