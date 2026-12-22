// Starts Blazor and takes the loading screen away once it is connected.
(function () {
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

    Blazor.start().then(function () {
        var loader = document.getElementById('blazor-loading');
        if (loader) loader.style.display = 'none';
    }).catch(function () {
        offerRetry('Failed to connect to the server.');
    });

    setTimeout(function () { offerRetry('Connection is taking longer than expected.'); }, 20000);

    if ('serviceWorker' in navigator) {
        window.addEventListener('load', function () {
            navigator.serviceWorker.register('/service-worker.js')
                .then(function (registration) { console.log('ServiceWorker registered: ', registration.scope); })
                .catch(function (error) { console.log('ServiceWorker registration failed: ', error); });
        });
    }
})();
