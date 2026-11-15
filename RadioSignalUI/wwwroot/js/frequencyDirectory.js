// Frequency Directory: the browser's own position, for the receiver location setting.
window.frequencyDirectory = {
    locate: () => new Promise((resolve, reject) => {
        if (!navigator.geolocation) {
            reject(new Error("This browser has no location service"));
            return;
        }
        navigator.geolocation.getCurrentPosition(
            p => resolve([p.coords.latitude, p.coords.longitude]),
            e => reject(new Error(e.message || "Location was refused")),
            { enableHighAccuracy: false, timeout: 15000, maximumAge: 600000 });
    }),
};
