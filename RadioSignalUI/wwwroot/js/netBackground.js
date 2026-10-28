// =============================================================================
// RADIO NET BACKGROUND - TUNING CONFIGURATION
// Adjust animation speed and particle density here by changing these numbers:
// =============================================================================
const NET_CONFIG = {
    // Speed multiplier: lower = slower & gentler, higher = faster (default: 0.55)
    speed: 0.35,

    // Target particle count on standard 1080p desktop (default: 180)
    // Mobile and ultrawide displays scale dynamically relative to this value.
    particleCount: 180,

    // Minimum particle floor for smaller screens, maximum ceiling for 4K/ultrawide
    minParticles: 80,
    maxParticles: 260,

    // Maximum distance in pixels between particles to form connecting network lines
    maxLineDistance: 180,

    // Mouse interactivity radius in pixels (repulsion distance)
    mouseRadius: 160
};
// =============================================================================

// Expose configuration globally for optional runtime tuning via browser devtools console
window.radioNetConfig = NET_CONFIG;

// Full-page interactive Vanta-style Net constellation animation
// Palette: Deep slate (#0b1017) with RF oscilloscope electric cyan & blue tones (no greens)
window.radioNetBackground = (function () {
    let animId = null;
    let canvas = null;
    let ctx = null;
    let width = 0;
    let height = 0;
    let particles = [];
    let mouse = { x: -1000, y: -1000, active: false };
    let resizeObserver = null;

    class Particle {
        constructor(w, h) {
            this.x = Math.random() * (w || window.innerWidth);
            this.y = Math.random() * (h || window.innerHeight);

            // Speed scaled by the top-level NET_CONFIG.speed multiplier
            const baseSpeed = (0.45 + Math.random() * 0.55) * NET_CONFIG.speed;
            const angle = Math.random() * Math.PI * 2;
            this.vx = Math.cos(angle) * baseSpeed;
            this.vy = Math.sin(angle) * baseSpeed;

            // Randomize size and cyan/blue accents (all purely blue & cyan tones)
            this.isMajor = Math.random() < 0.22;
            this.radius = this.isMajor ? (2.2 + Math.random() * 1.1) : (1.1 + Math.random() * 0.7);
            this.pulsePhase = Math.random() * Math.PI * 2;
        }

        update(w, h) {
            this.pulsePhase += 0.025;

            // Mouse interaction (gentle repulsion + fluid nudge)
            if (mouse.active) {
                const dx = this.x - mouse.x;
                const dy = this.y - mouse.y;
                const dist = Math.sqrt(dx * dx + dy * dy);
                if (dist < NET_CONFIG.mouseRadius && dist > 0) {
                    const force = (NET_CONFIG.mouseRadius - dist) / NET_CONFIG.mouseRadius;
                    this.x += (dx / dist) * force * 2.2;
                    this.y += (dy / dist) * force * 2.2;
                }
            }

            this.x += this.vx;
            this.y += this.vy;

            // Soft wrap / bounce at edges
            if (this.x < -20) this.x = w + 20;
            else if (this.x > w + 20) this.x = -20;

            if (this.y < -20) this.y = h + 20;
            else if (this.y > h + 20) this.y = -20;
        }

        draw(c) {
            const pulse = 0.85 + 0.15 * Math.sin(this.pulsePhase);
            const r = this.radius * pulse;

            c.beginPath();
            c.arc(this.x, this.y, r, 0, Math.PI * 2);

            if (this.isMajor) {
                c.fillStyle = '#bae6fd'; // Bright icy cyan-blue highlight node
                c.shadowColor = '#38bdf8';
                c.shadowBlur = 6;
            } else {
                c.fillStyle = '#38bdf8'; // Standard electric cyan node
                c.shadowColor = '#0ea5e9';
                c.shadowBlur = 3;
            }

            c.fill();
            c.shadowBlur = 0;
        }
    }

    function syncParticleCount() {
        const area = width * height;
        // Dynamically scale particles to screen area relative to standard 1080p (1920x1080)
        const referenceArea = 1920 * 1080;
        const calculated = Math.round((area / referenceArea) * NET_CONFIG.particleCount);
        const targetCount = Math.min(
            NET_CONFIG.maxParticles,
            Math.max(NET_CONFIG.minParticles, calculated)
        );

        while (particles.length < targetCount) {
            particles.push(new Particle(width, height));
        }
        if (particles.length > targetCount) {
            particles.length = targetCount;
        }
    }

    function onResize() {
        if (!canvas) return;

        const w = window.innerWidth || document.documentElement.clientWidth || document.body.clientWidth;
        const h = window.innerHeight || document.documentElement.clientHeight || document.body.clientHeight;

        if (w <= 0 || h <= 0) return;

        width = w;
        height = h;

        const dpr = Math.min(window.devicePixelRatio || 1, 2);
        canvas.width = Math.floor(w * dpr);
        canvas.height = Math.floor(h * dpr);
        canvas.style.width = w + 'px';
        canvas.style.height = h + 'px';

        if (ctx) {
            ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
        }

        syncParticleCount();

        // Reposition particles outside the new bounds
        for (let i = 0; i < particles.length; i++) {
            if (particles[i].x > width) particles[i].x = Math.random() * width;
            if (particles[i].y > height) particles[i].y = Math.random() * height;
        }
    }

    function onMouseMove(e) {
        mouse.x = e.clientX;
        mouse.y = e.clientY;
        mouse.active = true;
    }

    function onMouseLeave() {
        mouse.active = false;
        mouse.x = -1000;
        mouse.y = -1000;
    }

    function step() {
        if (!ctx || !canvas) return;
        ctx.clearRect(0, 0, width, height);

        const len = particles.length;
        const maxDist = NET_CONFIG.maxLineDistance;

        // 1. Draw connecting network lines & geometric triangle facets
        let facetCount = 0;
        const maxFacets = 45; // Performance cap for 60fps

        for (let i = 0; i < len; i++) {
            const p1 = particles[i];

            for (let j = i + 1; j < len; j++) {
                const p2 = particles[j];
                const dx = p1.x - p2.x;
                const dy = p1.y - p2.y;
                const dist = Math.sqrt(dx * dx + dy * dy);

                if (dist < maxDist) {
                    const norm = 1 - dist / maxDist;
                    const alpha = norm * 0.36;

                    ctx.beginPath();
                    ctx.moveTo(p1.x, p1.y);
                    ctx.lineTo(p2.x, p2.y);
                    ctx.strokeStyle = `rgba(56, 189, 248, ${alpha})`;
                    ctx.lineWidth = norm * 1.1 + 0.3;
                    ctx.stroke();

                    // Geometric triangle facet (Vanta NET 3D polygon effect)
                    if (facetCount < maxFacets && dist < maxDist * 0.72) {
                        for (let k = j + 1; k < len; k++) {
                            const p3 = particles[k];
                            const d13 = Math.hypot(p1.x - p3.x, p1.y - p3.y);
                            const d23 = Math.hypot(p2.x - p3.x, p2.y - p3.y);

                            if (d13 < maxDist * 0.72 && d23 < maxDist * 0.72) {
                                ctx.beginPath();
                                ctx.moveTo(p1.x, p1.y);
                                ctx.lineTo(p2.x, p2.y);
                                ctx.lineTo(p3.x, p3.y);
                                ctx.closePath();
                                ctx.fillStyle = 'rgba(56, 189, 248, 0.035)';
                                ctx.fill();
                                facetCount++;
                                break;
                            }
                        }
                    }
                }
            }

            // 2. Connect particles to mouse cursor when close
            if (mouse.active) {
                const mdx = p1.x - mouse.x;
                const mdy = p1.y - mouse.y;
                const mdist = Math.sqrt(mdx * mdx + mdy * mdy);
                if (mdist < NET_CONFIG.mouseRadius) {
                    const malpha = (1 - mdist / NET_CONFIG.mouseRadius) * 0.42;
                    ctx.beginPath();
                    ctx.moveTo(p1.x, p1.y);
                    ctx.lineTo(mouse.x, mouse.y);
                    ctx.strokeStyle = `rgba(56, 189, 248, ${malpha})`;
                    ctx.lineWidth = 1.0;
                    ctx.stroke();
                }
            }
        }

        // 3. Update & render particles
        for (let i = 0; i < len; i++) {
            particles[i].update(width, height);
            particles[i].draw(ctx);
        }

        animId = requestAnimationFrame(step);
    }

    return {
        init: function (canvasId) {
            this.destroy();
            canvas = document.getElementById(canvasId);
            if (!canvas) return;
            ctx = canvas.getContext('2d');

            particles = [];
            onResize();

            window.addEventListener('resize', onResize);
            window.addEventListener('orientationchange', onResize);
            window.addEventListener('mousemove', onMouseMove);
            window.addEventListener('mouseleave', onMouseLeave);

            if (window.ResizeObserver && document.body) {
                resizeObserver = new ResizeObserver(() => onResize());
                resizeObserver.observe(document.body);
            }

            animId = requestAnimationFrame(step);
        },

        destroy: function () {
            if (animId) {
                cancelAnimationFrame(animId);
                animId = null;
            }
            if (resizeObserver) {
                resizeObserver.disconnect();
                resizeObserver = null;
            }
            window.removeEventListener('resize', onResize);
            window.removeEventListener('orientationchange', onResize);
            window.removeEventListener('mousemove', onMouseMove);
            window.removeEventListener('mouseleave', onMouseLeave);
            canvas = null;
            ctx = null;
            particles = [];
        }
    };
})();
