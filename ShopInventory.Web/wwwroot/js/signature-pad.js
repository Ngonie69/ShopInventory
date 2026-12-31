// Signature Pad functionality
let signaturePad = null;
let canvas = null;
let ctx = null;
let isDrawing = false;
let lastX = 0;
let lastY = 0;

window.initializeSignaturePad = function (canvasId) {
    canvas = document.getElementById(canvasId);
    if (!canvas) return;

    fitToPhone(canvas);

    ctx = canvas.getContext('2d');
    ctx.strokeStyle = '#000';
    ctx.lineWidth = 2;
    ctx.lineCap = 'round';
    ctx.lineJoin = 'round';

    // Mouse events
    canvas.addEventListener('mousedown', startDrawing);
    canvas.addEventListener('mousemove', draw);
    canvas.addEventListener('mouseup', stopDrawing);
    canvas.addEventListener('mouseout', stopDrawing);

    // Touch events
    canvas.addEventListener('touchstart', handleTouchStart);
    canvas.addEventListener('touchmove', handleTouchMove);
    canvas.addEventListener('touchend', stopDrawing);
};

// A phone is narrower than the canvas, and the canvas swallows the swipe that would
// scroll it, so the far end could not be signed on. There it is made as wide as its
// box. The drawing area itself is resized, not the picture of it: a canvas scaled by
// CSS would put the line somewhere other than under the finger.
function fitToPhone(canvas) {
    const box = canvas.parentElement;
    if (!box || !window.matchMedia('(max-width: 699.98px)').matches) return;

    const boxStyle = getComputedStyle(box);
    const canvasStyle = getComputedStyle(canvas);
    const room = Math.floor(box.clientWidth
        - parseFloat(boxStyle.paddingLeft) - parseFloat(boxStyle.paddingRight)
        - parseFloat(canvasStyle.borderLeftWidth) - parseFloat(canvasStyle.borderRightWidth));

    if (room > 0 && room < canvas.width) {
        canvas.width = room;
    }
}

function startDrawing(e) {
    isDrawing = true;
    const rect = canvas.getBoundingClientRect();
    lastX = e.clientX - rect.left;
    lastY = e.clientY - rect.top;
}

function draw(e) {
    if (!isDrawing) return;

    const rect = canvas.getBoundingClientRect();
    const x = e.clientX - rect.left;
    const y = e.clientY - rect.top;

    ctx.beginPath();
    ctx.moveTo(lastX, lastY);
    ctx.lineTo(x, y);
    ctx.stroke();

    lastX = x;
    lastY = y;
}

function stopDrawing() {
    isDrawing = false;
}

function handleTouchStart(e) {
    e.preventDefault();
    const touch = e.touches[0];
    const mouseEvent = new MouseEvent('mousedown', {
        clientX: touch.clientX,
        clientY: touch.clientY
    });
    canvas.dispatchEvent(mouseEvent);
}

function handleTouchMove(e) {
    e.preventDefault();
    const touch = e.touches[0];
    const mouseEvent = new MouseEvent('mousemove', {
        clientX: touch.clientX,
        clientY: touch.clientY
    });
    canvas.dispatchEvent(mouseEvent);
}

window.clearSignaturePad = function () {
    if (ctx && canvas) {
        ctx.clearRect(0, 0, canvas.width, canvas.height);
    }
};

window.getSignatureData = function () {
    if (canvas) {
        return canvas.toDataURL('image/png');
    }
    return '';
};
