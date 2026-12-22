// Sets the theme before the page is painted. Loaded in the head, so it holds the first paint back.
(function () {
    try {
        var storedTheme = localStorage.getItem('app-theme');
        var theme = storedTheme
            ? storedTheme.replace(/"/g, '')
            : (window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light');
        // Remove quotes if stored as JSON string
        var htmlEl = document.documentElement;
        htmlEl.setAttribute('data-theme', theme);
        htmlEl.setAttribute('data-bs-theme', theme);
        htmlEl.classList.add(theme + '-theme');

        // Update color-scheme meta
        var metaCS = document.querySelector('meta[name="color-scheme"]');
        if (metaCS) metaCS.content = theme;

        // Update theme-color meta
        var metaTC = document.querySelector('meta[name="theme-color"]:not([media])');
        if (!metaTC) {
            metaTC = document.createElement('meta');
            metaTC.name = 'theme-color';
            document.head.appendChild(metaTC);
        }
        metaTC.content = theme === 'dark' ? '#071425' : '#F6F8FB';
    } catch (e) { }
})();
