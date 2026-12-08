(() => {
    const root = document.documentElement;
    root.classList.add('rz-icons-loading');

    document.fonts.load('1em "Material Symbols"').then(fonts => {
        if (fonts.length === 0) {
            console.error('The Radzen icon font is not registered.');
            return;
        }

        root.classList.remove('rz-icons-loading');
    }, () => {
        console.error('The Radzen icon font could not be loaded.');
    });
})();