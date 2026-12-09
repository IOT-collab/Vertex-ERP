(() => {
    'use strict';

    const root = document.documentElement;
    const motion = matchMedia('(prefers-reduced-motion: reduce)');
    const buttons = [...document.querySelectorAll('[data-winter-snow]')];
    const storageKey = 'vertex.winter.snow';
    let saved;
    try { saved = sessionStorage.getItem(storageKey); } catch {}
    let snow = !motion.matches && saved !== 'off';
    let animation;

    function rng(seed) {
        return () => {
            seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
            return seed / 4294967296;
        };
    }
    function shape(ctx, points, color) {
        ctx.fillStyle = color;
        ctx.beginPath();
        points.forEach(([x,y], index) => index ? ctx.lineTo(x,y) : ctx.moveTo(x,y));
        ctx.closePath();
        ctx.fill();
    }
    function pine(ctx,x,base,height,tone,ice,random) {
        const width=height*(.21+random()*.07);
        const tip=base-height;
        ctx.fillStyle=tone;
        ctx.fillRect(x-width*.09,base-height*.13,width*.18,height*.14);
        for(let level=0;level<6;level++){
            const t=level/6;
            const crown=tip+height*t*.73;
            const branch=width*(.32+t*.82);
            const depth=height*(.21+.05*t);
            const fall=depth*.16;
            shape(ctx,[[x,crown],[x+branch*.5,crown+depth*.69],[x+branch,crown+depth],[x+branch*.34,crown+depth-fall],[x,crown+depth+.13*depth],[x-branch*.38,crown+depth-fall],[x-branch,crown+depth],[x-branch*.48,crown+depth*.68]],tone);
            if(ice) shape(ctx,[[x,crown+depth*.1],[x+branch*.52,crown+depth*.73],[x+branch*.9,crown+depth*.96],[x+branch*.52,crown+depth*.84],[x+branch*.21,crown+depth*.94],[x,crown+depth*.71],[x-branch*.33,crown+depth*.81],[x-branch*.82,crown+depth*.93],[x-branch*.47,crown+depth*.65]],ice);
        }
    }
    function landscape(ctx,w,h,sidebar) {
        const random=rng(2026);
        if(sidebar){
            for(let i=0;i<15;i++) pine(ctx,i*w/13-14,h+8,30+random()*150,i%2?'#537e8c':'#386577','#a5cad5',random);
            return;
        }
        const sky=ctx.createLinearGradient(0,0,w*.7,h);
        sky.addColorStop(0,'#19384f');sky.addColorStop(.58,'#416d83');sky.addColorStop(1,'#95bcc9');
        ctx.fillStyle=sky;ctx.fillRect(0,0,w,h);
        const glow=ctx.createRadialGradient(w*.8,h*.2,0,w*.8,h*.2,h*.73);
        glow.addColorStop(0,'#e5f5eb8f');glow.addColorStop(1,'#d7f1ff00');
        ctx.fillStyle=glow;ctx.fillRect(0,0,w,h);
        ctx.fillStyle='#e4f4ee';ctx.beginPath();ctx.arc(w*.81,h*.23,h*.064,0,Math.PI*2);ctx.fill();
        for(let i=0;i<4;i++){
            const peaks=[[0,h*(.70+i*.05)]];
            for(let p=1;p<12;p++) peaks.push([p*w/11,h*(.42+i*.13+(random()-.50)*(.44-i*.07))]);
            peaks.push([w,h],[0,h]);
            shape(ctx,peaks,['#8aabba','#7399ad','#527b91','#386076'][i]);
            if(i===0) for (let p=2;p<peaks.length-2;p+=2){
                const [x,y]=peaks[p], left=peaks[p-1], right=peaks[p+1];
                if(y<left[1]&&y<right[1]) shape(ctx,[[x,y],[x+(right[0]-x)*.46,y+(right[1]-y)*.46],[x,y+12],[x+(left[0]-x)*.40,y+(left[1]-y)*.4]],'#d2e6ecbb');
            }
        }
        for(let i=0;i<Math.ceil(w/10);i++) pine(ctx,i*10,h*.79+random()*h*.1,h*(.09+random()*.20),'#305969',null,random);
        for(let i=0;i<Math.ceil(w/24);i++) pine(ctx,i*24,h*.94+random()*h*.07,h*(.18+random()*.34),'#204a56','#b4d7debc',random);
        const bank=ctx.createLinearGradient(0,h*.87,0,h);
        bank.addColorStop(0,'#e1f0ef');bank.addColorStop(1,'#a4c7d2');
        ctx.fillStyle=bank;ctx.beginPath();ctx.moveTo(0,h*.96);ctx.bezierCurveTo(w*.28,h*.83,w*.63,h*1.04,w,h*.89);ctx.lineTo(w,h);ctx.lineTo(0,h);ctx.fill();
        for(const [x,base,tall] of [[.57,1.02,.44],[.68,1.01,.64],[.88,1.03,.49],[.94,1.026,.78],[1.025,1.02,.58]]){
            pine(ctx,w*x,h*base,h*tall,'#123744','#d9efef',random);
        }
    }
    const canvases = [...document.querySelectorAll('[data-winter-scene]')].map(canvas => {
        const random = rng(1206);
        return {
            canvas,
            scene: document.createElement('canvas'),
            sidebar: canvas.dataset.winterScene === 'sidebar',
            width: 0,
            height: 0,
            scale: 1,
            flakes: Array.from({ length: 115 }, () => ({
                x: random(), y: random(), radius: .65 + random() * 2.15,
                speed: .022 + random() * .093, opacity: .35 + random() * .61
            }))
        };
    });

    function paint(now) {
        animation = undefined;
        if (root.dataset.themePreset !== 'winter' || document.hidden) return;

        for (const item of canvases) {
            const { canvas, scene, sidebar, flakes } = item;
            const width = canvas.clientWidth;
            const height = canvas.clientHeight;
            if (!width || !height) continue;

            const scale = Math.min(devicePixelRatio || 1, 2);
            const resized = width !== item.width || height !== item.height || scale !== item.scale;
            if (resized) {
                canvas.width = scene.width = Math.round(width * scale);
                canvas.height = scene.height = Math.round(height * scale);
                Object.assign(item, { width, height, scale });
                const background = scene.getContext('2d');
                background.setTransform(scale, 0, 0, scale, 0, 0);
                landscape(background, width, height, sidebar);
            }
            if (sidebar && !resized) continue;

            const ctx = canvas.getContext('2d');
            ctx.setTransform(1, 0, 0, 1, 0, 0);
            ctx.clearRect(0, 0, canvas.width, canvas.height);
            ctx.drawImage(scene, 0, 0);
            if (!snow || sidebar) continue;

            ctx.setTransform(scale, 0, 0, scale, 0, 0);
            const seconds = now / 1000;
            for (const flake of flakes) {
                const x = (flake.x * width + Math.sin(seconds * .75 + flake.y * 12) * 14 + width) % width;
                const y = ((flake.y + seconds * flake.speed) % 1) * height;
                ctx.fillStyle = 'rgba(242,252,255,' + flake.opacity + ')';
                ctx.beginPath();
                ctx.arc(x, y, flake.radius, 0, 2 * Math.PI);
                ctx.fill();
            }
        }
        if (snow) schedulePaint();
    }

    function schedulePaint() {
        if (animation === undefined) animation = requestAnimationFrame(paint);
    }

    function updateSnowButtons() {
        for (const button of buttons) {
            button.textContent = snow ? 'Snow on' : 'Snow off';
            button.setAttribute('aria-pressed', String(snow));
        }
        schedulePaint();
    }

    for (const button of buttons) {
        button.addEventListener('click', () => {
            snow = !snow;
            try { sessionStorage.setItem(storageKey, snow ? 'on' : 'off'); } catch {}
            updateSnowButtons();
        });
    }

    motion.addEventListener('change', event => {
        if (event.matches) snow = false;
        updateSnowButtons();
    });
    const observer = new ResizeObserver(schedulePaint);
    for (const { canvas } of canvases) observer.observe(canvas);
    new MutationObserver(schedulePaint).observe(root, {
        attributes: true, attributeFilter: ['data-theme-preset']
    });
    document.addEventListener('visibilitychange', schedulePaint);
    updateSnowButtons();
})();
