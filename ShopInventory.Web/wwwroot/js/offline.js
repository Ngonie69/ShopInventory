// offline.html's buttons, and its way back once there is a connection. Kept in the service worker's cache.
document.querySelector('[data-retry]').addEventListener('click', () => location.reload());
document.querySelector('[data-back]').addEventListener('click', () => history.back());
window.addEventListener('online', () => location.reload());
