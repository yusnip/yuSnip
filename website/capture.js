'use strict';

(() => {
  const stage = document.querySelector('#stage');
  const subject = document.querySelector('#subject');
  const selection = document.querySelector('#selection');
  const measure = document.querySelector('#measure');
  const controls = document.querySelector('#controls');
  const options = document.querySelector('#options');
  const penSettings = document.querySelector('#pen-settings');
  const noteSettings = document.querySelector('#note-settings');
  const explain = document.querySelector('#explain');
  const manual = document.querySelector('#manual');
  const aim = document.querySelector('#aim');
  const loupe = document.querySelector('#loupe');
  const marks = document.querySelector('#marks');
  const status = document.querySelector('#capture-status');
  const trySelect = document.querySelector('#try-select');
  const buttons = [...controls.querySelectorAll('[data-tool]')];
  const picture = document.createElement('canvas');
  const paper = picture.getContext('2d', { willReadFrequently: true });
  const ink = marks.getContext('2d');
  const scale = Math.min(window.devicePixelRatio || 1, 2);
  const clamp = (value, low, high) => Math.max(low, Math.min(value, high));
  let box = null;
  let drag = null;
  let active = '';
  let pen = '#ffcc55';
  let strokes = [];
  let drawing = null;
  let rgb = false;
  let shiftInDrag = false;

  // The visible title stays in HTML. Measure its actual glyphs for the loupe and capture.
  function readTitle() {
    picture.width = Math.round(stage.clientWidth * scale);
    picture.height = Math.round(stage.clientHeight * scale);
    paper.setTransform(scale, 0, 0, scale, 0, 0);
    paper.fillStyle = getComputedStyle(stage.closest('.cover')).backgroundColor;
    paper.fillRect(0, 0, stage.clientWidth, stage.clientHeight);
    const origin = stage.getBoundingClientRect();
    for (const line of stage.querySelectorAll('h1 span')) {
      const style = getComputedStyle(line);
      paper.fillStyle = style.color;
      paper.font = style.fontWeight + ' ' + style.fontSize + ' ' + style.fontFamily;
      paper.textBaseline = 'alphabetic';
      const baseline = document.createElement('i');
      baseline.style.cssText = 'display:inline-block;width:0;height:0;vertical-align:baseline';
      line.append(baseline);
      const y = baseline.getBoundingClientRect().top - origin.top;
      const node = line.firstChild;
      const range = document.createRange();
      for (let i = 0; i < node.length; i++) {
        range.setStart(node, i);
        range.setEnd(node, i + 1);
        paper.fillText(node.textContent[i], range.getBoundingClientRect().left - origin.left, y);
      }
      baseline.remove();
    }
  }

  function placePanel() {
    if (!box || controls.hidden) return;
    const width = controls.offsetWidth;
    const height = controls.offsetHeight;
    const below = box.y + box.h + 9;
    const above = box.y - 9 - height;
    controls.style.left = clamp(box.x + box.w - width, 0, stage.clientWidth - width) + 'px';
    controls.style.top = clamp(below + height <= stage.clientHeight || above < 0 ? below : above,
      0, stage.clientHeight - height) + 'px';
  }
  function placeBox() {
    const rect = {left: box.x+'px', top: box.y+'px', width: box.w+'px', height: box.h+'px'};
    Object.assign(selection.style, rect);
    Object.assign(marks.style, rect);
    selection.hidden = false;
    measure.textContent = Math.round(box.w) + ' × ' + Math.round(box.h);
    selection.style.setProperty('--tag-x', clamp(box.x, 0, stage.clientWidth - measure.offsetWidth - 2) - box.x + 'px');
    selection.style.setProperty('--tag-y', box.y > 24 ? '-25px' : '3px');
    placePanel();
  }
  function clearTool() {
    active = '';
    options.hidden = penSettings.hidden = noteSettings.hidden = manual.hidden = true;
    explain.textContent = '';
    marks.classList.remove('drawing');
    buttons.forEach(button => button.removeAttribute('aria-pressed'));
  }
  function reset() {
    box = drag = drawing = null;
    strokes = [];
    clearTool();
    selection.hidden = marks.hidden = controls.hidden = aim.hidden = loupe.hidden = true;
    trySelect.lastElementChild.textContent = '试着框选这行字';
    status.textContent = '';
  }
  function finishSelection() {
    drag = null;
    aim.hidden = loupe.hidden = true;
    controls.hidden = marks.hidden = false;
    marks.width = Math.max(1, Math.round(box.w * scale));
    marks.height = Math.max(1, Math.round(box.h * scale));
    placeBox();
    paint();
    trySelect.lastElementChild.textContent = '重新框选';
    status.textContent = '已选中 ' + measure.textContent + '，可选择标注工具。';
  }
  function selectTitle() {
    reset();
    const text = subject.getBoundingClientRect();
    const origin = stage.getBoundingClientRect();
    const x = Math.max(1, text.left - origin.left - 12);
    const y = Math.max(1, text.top - origin.top - 6);
    box = {x, y, w: Math.min(text.width + 23, stage.clientWidth - x - 2),
      h: Math.min(text.height + 12, stage.clientHeight - y - 2)};
    finishSelection();
  }
  trySelect.addEventListener('click', () => {
    if (box) reset();
    else selectTitle();
    stage.focus({preventScroll:true});
  });

  function point(event) {
    const r = stage.getBoundingClientRect();
    return {x:clamp(event.clientX-r.left, 0, stage.clientWidth), y:clamp(event.clientY-r.top, 0, stage.clientHeight)};
  }
  function magnify(x, y) {
    const c = loupe.querySelector('canvas').getContext('2d');
    c.fillStyle = getComputedStyle(stage.closest('.cover')).backgroundColor;
    c.fillRect(0,0,80,80);
    c.imageSmoothingEnabled = false;
    c.drawImage(picture,(x-8)*scale,(y-8)*scale,16*scale,16*scale,0,0,80,80);
    c.strokeStyle = '#a5a4ff'; c.lineWidth = 1;
    c.strokeRect(37.5,37.5,5,5);
    const pixel = paper.getImageData(clamp(Math.floor(x*scale),0,picture.width-1),
      clamp(Math.floor(y*scale),0,picture.height-1),1,1).data;
    const channels = Array.from(pixel.slice(0,3));
    loupe.querySelector('output').textContent = rgb ? channels.join(', ') : '#' + channels.map(v => v.toString(16).padStart(2,'0')).join('').toUpperCase();
    aim.hidden = loupe.hidden = false;
    aim.style.left = x+'px'; aim.style.top = y+'px';
    loupe.style.left = clamp(x + 105 < stage.clientWidth ? x + 15 : x - 100, 0, stage.clientWidth - loupe.offsetWidth)+'px';
    loupe.style.top = clamp(y + 16, 0, stage.clientHeight - loupe.offsetHeight)+'px';
  }
  function project(locked) {
    const {start,end} = drag;
    let dx = end.x - start.x;
    let dy = end.y - start.y;
    if (locked) {
      const sx = dx < 0 ? -1 : 1, sy = dy < 0 ? -1 : 1;
      const side = Math.min(Math.max(Math.abs(dx),Math.abs(dy)), sx < 0 ? start.x : stage.clientWidth-start.x,
        sy < 0 ? start.y : stage.clientHeight-start.y);
      dx = sx * side; dy = sy * side;
    }
    box = {x:start.x+Math.min(0,dx), y:start.y+Math.min(0,dy), w:Math.abs(dx), h:Math.abs(dy)};
    placeBox();
    magnify(start.x+dx,start.y+dy);
  }

  stage.addEventListener('pointerdown', event => {
    if (event.button !== 0 || !event.isPrimary || event.target.closest('#controls') || event.target === marks) return;
    reset();
    stage.focus({preventScroll:true});
    const start = point(event);
    drag = {start, end:start, id:event.pointerId};
    stage.setPointerCapture(event.pointerId);
  });
  window.addEventListener('pointermove', event => {
    if (drag?.id !== event.pointerId) return;
    drag.end = point(event);
    if (event.shiftKey) shiftInDrag = true;
    project(event.shiftKey);
  });
  window.addEventListener('pointerup', event => {
    if (drag?.id !== event.pointerId) return;
    drag.end = point(event);
    project(event.shiftKey);
    if (box.w < 4 || box.h < 4) selectTitle();
    else finishSelection();
  });
  window.addEventListener('pointercancel', event => { if (drag?.id === event.pointerId) reset(); });
  window.addEventListener('blur', () => { if (drag) reset(); shiftInDrag = false; });
  stage.addEventListener('keydown', event => {
    if (event.key === 'Escape') { reset(); stage.focus({preventScroll:true}); return; }
    if (event.target !== stage) return;
    if (event.key === 'Shift' && drag) { shiftInDrag = true; project(true); }
    if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); selectTitle(); buttons[0].focus({preventScroll:true}); }
    const offset = {ArrowLeft:[-1,0],ArrowRight:[1,0],ArrowUp:[0,-1],ArrowDown:[0,1]}[event.key];
    if (box && !drag && offset) {
      event.preventDefault();
      box.x = clamp(box.x+offset[0],0,stage.clientWidth-box.w);
      box.y = clamp(box.y+offset[1],0,stage.clientHeight-box.h);
      placeBox();
    }
  });
  stage.addEventListener('keyup', event => {
    if (event.key !== 'Shift' || event.target !== stage) return;
    if (drag) project(false);
    else if (!shiftInDrag) {
      rgb = !rgb;
      status.textContent = '放大镜取色格式为 ' + (rgb?'RGB':'HEX');
    }
    shiftInDrag = false;
  });

  function paint() {
    ink.setTransform(1,0,0,1,0,0);
    ink.clearRect(0,0,marks.width,marks.height);
    ink.setTransform(scale,0,0,scale,0,0);
    strokes.forEach(mark => drawMark(ink, mark));
    controls.querySelector('[data-tool=undo]').disabled = strokes.length === 0;
  }
  function drawMark(ctx, mark) {
    const p = mark.points;
    const first = p[0], last = p[p.length-1];
    ctx.strokeStyle = ctx.fillStyle = mark.color;
    ctx.lineWidth = mark.weight; ctx.lineJoin = ctx.lineCap = 'round';
    ctx.beginPath();
    if (mark.kind === 'text') {
      ctx.font = '20px "Microsoft YaHei UI", sans-serif';
      ctx.fillText(mark.text, first.x, first.y);
    } else if (mark.kind === 'shape') {
      ctx.strokeRect(first.x, first.y, last.x-first.x, last.y-first.y);
    } else if (mark.kind === 'number') {
      ctx.arc(first.x,first.y,12,0,Math.PI*2); ctx.fill();
      ctx.fillStyle = '#271b54'; ctx.font = 'bold 14px sans-serif';
      ctx.fillText(mark.text,first.x-ctx.measureText(mark.text).width/2,first.y+5);
    } else {
      ctx.moveTo(first.x,first.y);
      if (mark.kind === 'arrow' && p.length>1) {
        ctx.lineTo(last.x,last.y);
        const angle = Math.atan2(last.y-first.y,last.x-first.x);
        for (const tilt of [-.5,.5]) {
          ctx.moveTo(last.x,last.y);
          ctx.lineTo(last.x-12*Math.cos(angle+tilt),last.y-12*Math.sin(angle+tilt));
        }
      } else {
        for (const dot of p) ctx.lineTo(dot.x,dot.y);
        if (p.length === 1) ctx.lineTo(first.x+.01,first.y);
      }
      ctx.stroke();
    }
  }
  const hitTest = document.createElement('canvas');
  hitTest.width = hitTest.height = 9;
  const hit = hitTest.getContext('2d', {willReadFrequently:true});
  function eraseAt(point) {
    for (let i=strokes.length-1; i>=0; i--) {
      hit.setTransform(1,0,0,1,0,0);
      hit.clearRect(0,0,9,9);
      hit.translate(4-point.x,4-point.y);
      drawMark(hit,strokes[i]);
      if (hit.getImageData(0,0,9,9).data.some((value,index) => index%4 === 3 && value)) {
        strokes.splice(i,1);
        paint();
        break;
      }
    }
  }
  function localPoint(event) {
    const bounds = marks.getBoundingClientRect();
    return {x:event.clientX-bounds.left,y:event.clientY-bounds.top};
  }
  marks.addEventListener('pointerdown', event => {
    if (drawing !== null || !event.isPrimary || event.button !== 0) return;
    if (active === 'eraser') {
      drawing = event.pointerId;
      marks.setPointerCapture(event.pointerId);
      eraseAt(localPoint(event));
      return;
    }
    const text = active === 'number' ? String(strokes.filter(mark => mark.kind==='number').length+1) : document.querySelector('#note').value;
    strokes.push({kind:active, color:pen, weight:Number(document.querySelector('#weight').value), text, points:[localPoint(event)]});
    drawing = event.pointerId;
    marks.setPointerCapture(event.pointerId);
    paint();
  });
  function extendMark(event) {
    if (drawing !== event.pointerId || !strokes.length) return;
    if (active === 'eraser') { eraseAt(localPoint(event)); return; }
    strokes[strokes.length-1].points.push(localPoint(event));
    paint();
  }
  marks.addEventListener('pointermove',extendMark);
  marks.addEventListener('pointerup',event => { extendMark(event); if (drawing === event.pointerId) drawing = null; });
  marks.addEventListener('lostpointercapture',() => { drawing = null; });

  function capture() {
    const result = document.createElement('canvas');
    result.width = marks.width; result.height = marks.height;
    const ctx = result.getContext('2d');
    ctx.drawImage(picture,box.x*scale,box.y*scale,box.w*scale,box.h*scale,0,0,result.width,result.height);
    ctx.drawImage(marks,0,0);
    return result;
  }
  function pin(result) {
    document.querySelector('.capture-pin')?.remove();
    const frame = document.createElement('aside');
    frame.className = 'capture-pin';
    frame.setAttribute('aria-label','本页贴图');
    result.setAttribute('aria-label','刚刚截取的标题及标注');
    const close = document.createElement('button');
    close.type = 'button'; close.textContent = '×'; close.setAttribute('aria-label','关闭本页贴图');
    close.onclick = () => { frame.remove(); trySelect.focus({preventScroll:true}); };
    frame.append(result,close); document.body.append(frame);
    let grip = null;
    result.addEventListener('pointerdown', event => {
      if (event.button !== 0 || !event.isPrimary) return;
      const bounds = frame.getBoundingClientRect();
      grip = {x:event.clientX-bounds.left, y:event.clientY-bounds.top};
      result.setPointerCapture(event.pointerId);
    });
    result.addEventListener('pointermove', event => {
      if (!grip || !result.hasPointerCapture(event.pointerId)) return;
      frame.style.left = clamp(event.clientX-grip.x, 0, document.documentElement.clientWidth-frame.offsetWidth-12)+'px';
      frame.style.top = clamp(event.clientY-grip.y, 14, window.innerHeight-frame.offsetHeight)+'px';
      frame.style.bottom = frame.style.right = 'auto';
    });
    result.addEventListener('lostpointercapture', () => { grip = null; });
    close.focus({preventScroll:true});
  }
  const notes = {
    ai:['把选区交给已配置的模型分析。','sec-08'], mosaic:['给选区中的敏感内容打码。','sec-03'],
    spotlight:['压暗周围，突出想讨论的细节。','sec-03'], long:['纵向或横向拼接超出一屏的内容。','sec-09'],
    record:['录下选区内的操作，导出视频或 GIF。','sec-record'], ocr:['从选区提取文字。','sec-06'],
    translate:['识别文字，再交给配置的翻译服务。','sec-07'], matte:['提取主体，保留透明背景。','sec-matting'],
    watermark:['给截图叠加水印。','sec-03']
  };
  buttons.forEach(button => button.addEventListener('click', () => {
    const key = button.dataset.tool;
    if (key === 'cancel') { reset(); stage.focus({preventScroll:true}); return; }
    if (['save','saveas','confirm','pin'].includes(key)) {
      const result = capture();
      reset();
      stage.focus({preventScroll:true});
      if (key === 'pin') pin(result);
      else {
        const link = document.createElement('a');
        link.download = 'yuSnip-选区.png'; link.href = result.toDataURL('image/png'); link.click();
        status.textContent = '已导出本次框选的 PNG。';
      }
      return;
    }
    if (key === 'undo') {
      strokes.pop(); paint(); status.textContent = '已移除最近一笔。'; return;
    }
    clearTool();
    active = key; button.setAttribute('aria-pressed','true'); options.hidden = false;
    if (notes[key]) {
      const [description,section] = notes[key];
      explain.textContent = description;
      manual.textContent = '桌面版用法 ↗'; manual.href = 'https://yusnip.top/docs.html#'+section; manual.hidden = false;
    } else {
      marks.classList.add('drawing');
      penSettings.hidden = key === 'eraser';
      if (key === 'eraser') explain.textContent = '在选区内擦过要移除的标注';
      noteSettings.hidden = key !== 'text';
      if (key === 'text') explain.textContent = '点选区放置文字';
      if (key === 'number') explain.textContent = '点选区放置序号';
    }
    placePanel();
  }));
  penSettings.querySelectorAll('[data-color]').forEach(button => button.addEventListener('click', () => {
    pen = button.dataset.color;
    penSettings.querySelectorAll('[data-color]').forEach(item => item.setAttribute('aria-pressed',String(item===button)));
  }));
  const observer = new ResizeObserver(() => { reset(); readTitle(); });
  observer.observe(stage);
  document.fonts.ready.then(readTitle);
})();

