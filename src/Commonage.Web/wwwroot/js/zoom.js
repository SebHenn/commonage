// The zoom viewer of an item page: one dialog, OpenSeadragon inside it, our own buttons. site.js loads this and
// OpenSeadragon only when someone asks for a photo to be zoomed, so a page without that press loads neither.
(() => {
    const dialog = document.querySelector('[data-zoom-dialog]');
    if (!dialog || typeof OpenSeadragon === 'undefined')
        return;
    const area = dialog.querySelector('[data-zoom-area]');
    let viewer = null;
    let opener = null;

    dialog.querySelector('[data-zoom-in]').addEventListener('click', () => viewer?.viewport.zoomBy(1.5) && viewer.viewport.applyConstraints());
    dialog.querySelector('[data-zoom-out]').addEventListener('click', () => viewer?.viewport.zoomBy(1 / 1.5) && viewer.viewport.applyConstraints());
    dialog.querySelector('[data-zoom-home]').addEventListener('click', () => viewer?.viewport.goHome());
    dialog.querySelector('[data-zoom-close]').addEventListener('click', () => dialog.close());

    // Escape and the close button both end here: the viewer is taken down and the focus goes back to the button that opened it.
    dialog.addEventListener('close', () => {
        viewer?.destroy();
        viewer = null;
        opener?.focus();
    });

    window.CommonageZoom = {
        open(button) {
            opener = button;
            area.setAttribute('aria-label', button.dataset.zoomLabel ?? '');
            dialog.showModal();
            viewer = OpenSeadragon({
                element: area,
                tileSources: button.dataset.zoom,
                showNavigationControl: false,
                showNavigator: false,
                gestureSettings: { pinchRotate: false },
                maxZoomPixelRatio: 2,
                visibilityRatio: 1,
                animationTime: matchMedia('(prefers-reduced-motion: reduce)').matches ? 0 : 1.2
            });
            area.focus();
        }
    };
})();
