'use strict';

const proof = document.querySelector('#proof');
const surface = document.querySelector('#ink');
const feedback = document.querySelector('#feedback');
const params = document.querySelector('#params');
const guide = document.querySelector('#guide');
const views = [...document.querySelectorAll('[data-view]')];
const tools = [...document.querySelectorAll('[data-tool]')];
const svgNS = 'http://www.w3.org/2000/svg';

const toolNotes = {
  ai: ['在客户端配置模型后，把选区交给 AI 识图。', 'sec-08'],
  mosaic: ['在截图中涂过敏感信息，导出时保留马赛克。', 'sec-03'],
  spotlight: ['压暗周围的内容，让读者先看选中的位置。', 'sec-03'],
  long: ['纵向或横向滚动，把超出一屏的内容拼成一张图。', 'sec-09'],
  record: ['录下选区内的操作，导出视频或 GIF。', 'sec-record'],
  ocr: ['从选区提取文字，再复制到剪贴板。', 'sec-06'],
  translate: ['识别选中文字，并调用已配置的翻译服务。', 'sec-07'],
  matte: ['提取主体，得到带透明背景的图像。', 'sec-matting'],
  brush: ['拖动画笔，圈出你想讨论的地方。', 'sec-03'],
  arrow: ['从纸上拖出一支箭头，指给对方看。', 'sec-03'],
  text: ['在截图上直接写下反馈，文字跟着上下文一起留下。', 'sec-03'],
  shape: ['用轮廓标出画面中的一处范围。', 'sec-03'],
  number: ['按顺序落下序号，让读者跟着步骤走。', 'sec-03'],
  watermark: ['给截图叠加水印，再次点按可以关闭。', 'sec-03'],
  eraser: ['客户端支持擦除标注，也能在参数条里清除全部标注。', 'sec-03'],
  pin: ['把截图钉在桌面上，切换窗口时也可对照。', 'sec-05'],
  save: ['按配置的路径直接保存截图。', 'sec-02'],
  saveas: ['在保存对话框里选择文件名和位置。', 'sec-02'],
  confirm: ['在客户端结束标注并按配置完成截图。点上方「修订」可以查看示例的修改结果。', 'sec-02'],
  cancel: ['退出本次截图。点上方「原稿」可以查看校样的初始状态。', 'sec-02']
};
let pen = '#c84040';
let mode = 'brush';
let stroke = null;

function selectView(state) {
  finishStroke();
  proof.dataset.state = state;
  views.forEach(button => button.setAttribute('aria-pressed', String(button.dataset.view === state)));
  params.hidden = state !== 'marked' || !['brush', 'arrow'].includes(mode);
  feedback.textContent = {
    original: '原稿里的日期比标题向右错开了一格。',
    marked: '试着在纸上画一笔，再切到修订稿看日期的位置。',
    revised: '日期已向左移动，与标题左边对齐。'
  }[state];
  surface.style.pointerEvents = state === 'marked' && !params.hidden ? 'auto' : 'none';
}
views.forEach(button => button.addEventListener('click', () => selectView(button.dataset.view)));

tools.forEach(button => button.addEventListener('click', () => {
  const key = button.dataset.tool;
  if (key === 'undo') {
    const previous = surface.lastElementChild;
    previous?.remove();
    selectView('marked');
    feedback.textContent = previous ? '已撤销上一笔。' : '先用画笔或箭头在纸上标注，再点撤销。';
    return;
  }
  mode = key;
  selectView('marked');
  tools.forEach(item => item.setAttribute('aria-pressed', String(item === button)));
  const [note, section] = toolNotes[key];
  feedback.textContent = button.getAttribute('aria-label') + ' · ' + note;
  guide.href = 'https://yusnip.top/docs.html#' + section;
}));
document.querySelector('[data-tool=brush]').setAttribute('aria-pressed', 'true');

const colors = [...document.querySelectorAll('[data-pen]')];
colors.forEach(button => button.addEventListener('click', () => {
  pen = button.dataset.pen;
  colors.forEach(swatch => swatch.setAttribute('aria-pressed', String(swatch === button)));
}));

function point(event) {
  const rect = surface.getBoundingClientRect();
  return {
    x: Math.max(0, Math.min(rect.width, event.clientX - rect.left)),
    y: Math.max(0, Math.min(rect.height, event.clientY - rect.top))
  };
}

function finishStroke() {
  if (!stroke) return;
  const id = stroke.id;
  stroke = null;
  if (surface.hasPointerCapture(id)) surface.releasePointerCapture(id);
}

surface.addEventListener('pointerdown', event => {
  if (stroke || event.button !== 0 || params.hidden) return;
  const start = point(event);
  const path = document.createElementNS(svgNS, 'path');
  path.setAttribute('fill', 'none');
  path.setAttribute('stroke', pen);
  path.setAttribute('stroke-width', document.querySelector('#weight').value);
  path.setAttribute('stroke-linecap', 'round');
  path.setAttribute('stroke-linejoin', 'round');
  // Store each mark in its own coordinate space so it follows the paper on resize.
  const layer = document.createElementNS(svgNS, 'svg');
  const bounds = surface.getBoundingClientRect();
  layer.setAttribute('viewBox', '0 0 ' + bounds.width + ' ' + bounds.height);
  layer.setAttribute('preserveAspectRatio', 'none');
  layer.append(path);
  surface.append(layer);
  const move = 'M ' + start.x + ' ' + start.y;
  path.setAttribute('d', move + ' l 0.01 0');
  stroke = { id: event.pointerId, start, path, move };
  surface.setPointerCapture(event.pointerId);
});
function extendStroke(event) {
  if (!stroke || event.pointerId !== stroke.id) return;
  const { x, y } = point(event);
  if (mode === 'arrow') {
    const angle = Math.atan2(y - stroke.start.y, x - stroke.start.x);
    const length = Math.min(14, Math.hypot(y - stroke.start.y, x - stroke.start.x) / 2);
    const wing = turn => (x - length * Math.cos(angle + turn)) + ' ' + (y - length * Math.sin(angle + turn));
    stroke.path.setAttribute('d', stroke.move + ' L ' + x + ' ' + y + ' M ' + wing(.48) + ' L ' + x + ' ' + y + ' L ' + wing(-.48));
  } else {
    stroke.move += ' L ' + x + ' ' + y;
    stroke.path.setAttribute('d', stroke.move);
  }
}
surface.addEventListener('pointermove', extendStroke);
surface.addEventListener('pointerup', event => {
  if (stroke?.id !== event.pointerId) return;
  extendStroke(event);
  finishStroke();
});
surface.addEventListener('pointercancel', finishStroke);
surface.addEventListener('lostpointercapture', finishStroke);

const border = document.querySelector('.select-border');
new ResizeObserver(() => {
  document.querySelector('#dimensions').textContent = border.offsetWidth + ' × ' + border.offsetHeight;
}).observe(border);

// Start the narrow view at the active pen, keeping both ends of the row reachable.
const railViewport = document.querySelector('.rail-scroll');
const brush = document.querySelector('[data-tool=brush]');
if (railViewport.scrollWidth > railViewport.clientWidth) {
  railViewport.scrollLeft = brush.getBoundingClientRect().left - railViewport.getBoundingClientRect().left
    - (railViewport.clientWidth - brush.offsetWidth) / 2;
}

