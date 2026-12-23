(() => {
  'use strict';
  const $ = id => document.getElementById(id);
  const all = selector => [...document.querySelectorAll(selector)];
  const canvas = $('discView');
  const ctx = canvas.getContext('2d');
  const clamp = (v, a, b) => Math.min(b, Math.max(a, v));
  const defaults = {mode:'tri', low:80, high:180, fit:'cover', zoom:1, offsetX:0, offsetY:0, label:'ART_DVD', preset:0, strategy:'auto', fitInk:false, multiExtent:false, autoGray:true, format:'iso'};
  const strategyHints = {
    auto:'笔画受遮挡时尝试缩放避让',
    original:'保持尺寸，尽量保护笔画',
    spread:'保持尺寸，分散利用各处灰区'
  };
  const s = {...defaults};
  let boot=null, firstState=true;
  let image = null, items = [], presets = [], result = null, view = 'live', busy = false;
  let frame = 0, drag = null, live = null, source = null, stateId = 0;

  const post = (action, data = {}) => {
    try {
      if(window.chrome?.webview) window.chrome.webview.postMessage({action,...data});
      else window.webkit.messageHandlers.studio.postMessage(JSON.stringify({action, ...data}));
    } catch (e) {
      fail('请从 DiscWeave 的桌面启动器打开工作台。');
    }
  };
  function bytes(n) {
    if (!n) return '0 B';
    const i = Math.min(4, Math.floor(Math.log(n)/Math.log(1024)));
    const value = n / (1024 ** i);
    return value.toFixed(i === 0 ? 0 : value >= 100 ? 1 : 2) + ' ' + ['B','KiB','MiB','GiB','TiB'][i];
  }
  const slotBoot = () => ['linux-live','ram-boot','stream-boot','guard-boot'].includes(s.format);
  const bootMode = () => s.format==='keep-boot' || s.format==='boot' || s.format==='hybrid' || s.format==='hybrid-full' || slotBoot();
  const slots = () => s.format==='guard-archive' || s.format==='archive' || slotBoot();
  const isoMode = () => s.format==='iso';
  const total = () => bootMode() ? Number(boot?.bytes || 0) : items.reduce((a,item)=>a+Number(item.bytes),0);
  const capacity = () => (presets[s.preset]?.sectors || 0)*2048;
  const validLabel = () => bootMode() || /^[A-Z0-9_]{1,16}$/.test(s.label);
  const canPlan = () => image && presets.length && !busy && validLabel() && total()<=capacity() && (!bootMode() || boot);
  const preset = () => presets[s.preset] || {outer:58.23,inner:24.06};
  const pressed = (selector, key, value) => all(selector).forEach(b=>b.setAttribute('aria-pressed', String(b.dataset[key] === value)));
  function notice(message, isError = false, reveal = false) {
    $('notice').hidden = !message;
    $('message').textContent = message;
    $('notice').classList.toggle('error',isError);
    $('noticeIcon').setAttribute('href',isError ? '#warn' : '#tick');
    $('reveal').hidden = !reveal;
  }
  function controls() {
    const ready = !!image && presets.length > 0;
    all('.edit').forEach(b=>b.disabled = busy);
    $('files').disabled = $('folderAdd').disabled = $('label').disabled = busy || bootMode();
    $('boot').disabled = busy || !bootMode();
    $('multiExtent').disabled = busy || !isoMode();
    $('clear').disabled = busy || bootMode() || !items.length;
    $('plan').disabled = $('export').disabled = !canPlan();
    $('proof').disabled = !result?.preview;
    $('map').disabled = !result?.map;
    $('label').setAttribute('aria-invalid',String(!validLabel()));
    if (!busy) {
      $('status').textContent = !ready ? '等待载入' : !validLabel() ? '卷标应为 1–16 位大写字母、数字或下划线' :
        bootMode() && !boot ? (s.format==='linux-live'?'请选择 Alpine Standard、Debian Live 或 Ubuntu Server 的 x86-64 ISO':s.format==='keep-boot'?'请在左侧选择含 El Torito 启动目录的 ISO':'请先在左侧选择 Ubuntu Server 26.04.1 amd64 原版 ISO') :
        total()>capacity() ? '文件总量超出盘片容量' : result ? '精确排布已完成' :
        s.format==='linux-live' ? '将检测启动环境并创建 GRUB 入口。启动时请使用第一台光驱，未支持 Secure Boot。' :
        s.format==='guard-archive' ? '文件按灰点分散保存，校验与索引随盘写入。使用还原工具提取。' :
        s.format==='keep-boot' ? '保留原镜像全部字节 · 仅在剩余外圈绘图。启动能力以原盘和实测为准。' :
        s.format==='guard-boot' ? '100+5 纠错 · 按需修复内层 ISO。引导区不受保护，安装期间请保留光盘。' :
        s.format==='stream-boot' ? '实验模式 · 按 256 KiB 校验，使用第一台光驱。安装期间请保留光盘。' :
        s.format==='ram-boot' ? '实验模式 · 启动时先还原并校验整个 ISO，建议至少 5 GiB 内存。' :
        s.format==='archive' ? '归档盘需用还原工具读取，盘内附带 Python 脚本。' :
        s.format.startsWith('hybrid') ? '启动时扩展 initrd 挂载 UDF。大量碎片可能减慢读取，请先测试。' :
        bootMode() ? '仅重排所选启动镜像，不合并随盘文件' :
        s.format==='udf' ? '实验模式 · 大量碎片可能减慢读取，请在目标设备上验证兼容性' :
        s.multiExtent ? '实验模式 · 保留文件名，单文件最多 32 段，兼容性取决于读取器' : '就绪 · 可精确排布或直接导出';
    }
  }
  function progress(message, value = 0, cancellable=true) {
    busy = true;
    drag = null;
    document.body.classList.remove('drag');
    document.body.classList.add('busy');
    $('progress').hidden = false;
    $('cancel').hidden = !cancellable;
    const pct = Math.round(clamp(Number(value)||0,0,1)*100);
    $('status').textContent = message || '处理中…';
    $('status').title = $('status').textContent;
    $('percent').textContent = pct + '%';
    $('progress').firstElementChild.style.width = pct + '%';
    controls();
  }
  function idle() {
    busy = false;
    document.body.classList.remove('busy');
    $('progress').hidden = $('cancel').hidden = true;
    $('cancel').disabled = false;
    $('percent').textContent = $('status').title = '';
    controls();
  }
  function fail(message) {
    idle();
    notice(message,true);
    $('status').textContent = '操作未完成';
  }
  function icon(name) {
    const svg = document.createElementNS('http://www.w3.org/2000/svg','svg');
    const use = document.createElementNS(svg.namespaceURI,'use');
    use.setAttribute('href','#'+name); svg.append(use); return svg;
  }
  function updateFiles() {
    const startup=bootMode();
    $('format').value=s.format;
    document.querySelector('.left').classList.toggle('archive-guard',['linux-live','guard-archive'].includes(s.format));
    $('formatFootnote').textContent=s.format==='linux-live'?'Linux · 按需修复':s.format==='keep-boot'?'光盘启动 · 原版布局':s.format==='guard-archive'?'纠错归档 · 自动修复':s.format==='guard-boot' ? '启动 DVD · 100+5 纠错' : s.format==='stream-boot' ? '启动 DVD · 按需读取' : s.format==='ram-boot' ? '启动 DVD · 先还原至内存' : s.format==='archive' ? '归档 DVD · 顺序读取' : s.format.startsWith('hybrid') ? '启动 DVD · ISO + UDF' : startup ? '启动 DVD · BIOS + UEFI' :
      isoMode() ? '数据 DVD · ISO 9660 + Joliet' : '数据 DVD · UDF 2.01';
    $('usageLabel').textContent=startup?'镜像大小':'文件用量';
    $('sourceIcon').setAttribute('href',startup?'#disc':'#folder');
    $('sourceTitle').textContent=startup?'启动镜像':'随盘文件';
    $('label').value=s.format==='linux-live'?'DIS_LIVE':startup?'沿用启动镜像卷标':s.label;
    $('clear').hidden=$('addFiles').hidden=$('fileview').hidden=startup;
    $('bootPanel').hidden=!startup;
    $('bootNote').textContent=s.format==='linux-live'?'实验版 · 自动检测 Alpine LTS、Debian Live 和 casper。仅限 x86-64。':s.format==='keep-boot'?'支持含 El Torito 目录的 ISO 9660。镜像原样保留，图案适配剩余外圈。':'仅支持已验证的 Ubuntu Server 26.04.1 amd64 原版镜像。';
    $('bootAction').textContent=boot?'更换启动 ISO':'选择启动 ISO';
    $('bootName').hidden=!boot;
    $('bootName').title=$('bootName').textContent=boot?.name || '';
    $('extentOption').hidden=!isoMode();
    $('modeNote').hidden=isoMode();
    $('restore').hidden=!slots();
    $('strategies').hidden=slots() || ['keep-boot','hybrid-full'].includes(s.format);
    $('modeNote').textContent=s.format==='linux-live'?'按需读取 · 外层引导区不受保护':s.format==='guard-archive'?'提取时自动纠错 · 盘上含双份索引':s.format==='keep-boot'?'不重排原系统 · 启动兼容性需实测':s.format==='guard-boot'?'自动修复内层 ISO · 外层引导不受保护':s.format==='stream-boot'?'实验模式 · 需保持光盘在第一台光驱内':s.format==='ram-boot'?'实验模式 · 建议至少 5 GiB 内存':s.format==='archive'?'顺序归档 · 需还原后使用':s.format==='hybrid-full'?'大容量系统文件也会分段，读取较慢':s.format==='hybrid'?'启动区连续 · 软件包用 UDF 散排':startup?'保留 BIOS 和 UEFI 引导':'请挂载读取，7-Zip 23.01 不支持长分段链';
    $('items').replaceChildren();
    $('empty').hidden = items.length>0;
    if(!startup)items.forEach((item,index)=>{
      const el=document.createElement('li'), info=document.createElement('div');
      const name=document.createElement('div'), detail=document.createElement('div');
      const remove=document.createElement('button');
      el.className='file'; name.className='truncate'; detail.className='minor';
      name.title = name.textContent = item.name;
      const folder = item.folder || item.isDir || item.count !== 1;
      detail.textContent = (folder ? item.count+' 项 · ' : '') + bytes(item.bytes);
      remove.className='icon edit'; remove.append(icon('close'));
      remove.title = '移除 '+item.name; remove.setAttribute('aria-label',remove.title);
      remove.onclick=()=>post('remove',{index});
      info.append(name,detail); el.append(icon(folder?'folder':'file'),info,remove);
      $('items').append(el);
    });
    const count=startup ? boot?.count || 0 : items.reduce((sum,item)=>sum + (item.count ?? 1),0);
    $('count').textContent = count+(startup?' 个镜像':' 个文件');
    updateStorage();
  }
  function updateStorage() {
    const qty = total(), cap = capacity(), pct = cap ? qty/cap*100 : 0;
    $('preset').title = preset().name || '';
    $('usage').style.width = qty ? Math.max(.6, Math.min(100,pct))+'%' : '0';
    $('used').textContent = bytes(qty);
    $('capacity').textContent = '/ '+bytes(cap);
    $('usage').parentElement.parentElement.classList.toggle('over',qty>cap);
    const hasIso=!bootMode() && items.some(item=>!item.folder && /\.iso$/i.test(item.name));
    $('limit').textContent = qty>cap ? '超出盘片容量 '+bytes(qty-cap) :
      hasIso ? 'ISO 作为文件归档，不能直接启动。' : '';
    $('radius').textContent = 'R '+Number(preset().inner).toFixed(2)+' – '+Number(preset().outer).toFixed(2)+' mm';
  }
  function updateEditor() {
    pressed('[data-tone]','tone',s.mode);
    pressed('[data-fit]','fit',s.fit);
    pressed('[data-strategy]','strategy',s.strategy);
    $('fitInkOption').hidden=!slots();
    $('autoGrayOption').hidden=!['linux-live','guard-archive'].includes(s.format);
    $('autoGray').checked=s.autoGray;
    $('fitInk').checked=s.fitInk;
    $('multiExtent').checked=isoMode() && s.multiExtent;
    $('strategyHint').textContent=['linux-live','guard-archive'].includes(s.format)?(s.autoGray?'增加灰点会降低反差，请先预览。':'保持原图色阶，灰区不足时停止。'):s.format==='keep-boot'?'图案按可绘半径重新映射，精确排布后可查看效果。':slots()?(s.fitInk?'按最外侧笔画等比放大，灰区不足会提示':'保留画布尺寸，文件写进笔画间的灰色空隙'):s.format==='hybrid-full'?'固定尺寸，允许数据覆盖部分笔画':strategyHints[s.strategy];
    $('lowRow').hidden=s.mode==='light'; $('highRow').hidden=s.mode==='dark';
    const black=s.mode==='light'?0:s.low;
    const white=s.mode==='dark'?0:255-s.high;
    [...$('tones').children].forEach((e,i)=>e.style.flexGrow=[black,256-black-white,white][i]);
    for(const id of ['low','high','zoom']) {
      const c=$(id);
      c.value=id==='zoom'?Math.round(100*s.zoom):s[id];
      c.style.setProperty('--v', ((c.value-c.min)/(c.max-c.min)*100)+'%');
      c.nextElementSibling.textContent=c.value+(id==='zoom'?'%':'');
    }
    $('x').textContent='X '+(s.offsetX*100).toFixed(1)+'%';
    $('y').textContent='Y '+(s.offsetY*100).toFixed(1)+'%';
  }
  function coverage(lost, marked) {
    if(!marked || !lost)return '0%';
    const percent=100*lost/marked;
    return percent<.01 ? '<0.01%' : percent.toFixed(2)+'%';
  }
  function viewHint(stats) {
    const hint=$('viewHint');
    hint.title='';
    if(view==='live') {
      hint.textContent='拖动盘面移动图案 · 滚轮缩放';
      return;
    }
    if(s.format==='keep-boot'){
      hint.textContent=stats.platforms.join(' / ')+' 引导项 · 外圈从 '+stats.artworkStartMm.toFixed(2)+' mm 起 · 可绘扇区 '+(100*stats.artworkSectors/stats.totalSectors).toFixed(1)+'%';
      return;
    }
    if(slots()){
      hint.textContent=view==='map'?'混合扇区内的数据 '+bytes(stats.mixedBytes)+' · '+stats.sharedSectors.toLocaleString('zh-CN')+' 个共用扇区':
        '图案 '+(stats.selectedScale*100).toFixed(2)+'% · 距外缘 '+stats.outerMarginMm.toFixed(2)+' mm · '+(stats.reservedSamples?'保留区覆盖 '+stats.reservedSamples.toLocaleString('zh-CN')+' 点':'文件遮挡 0%');
      if(['linux-live','guard-archive'].includes(s.format) && view!=='map'){
        const gray=stats.initialInk ? (100*stats.convertedSamples/stats.initialInk).toFixed(2) : '0';
        hint.textContent=(stats.bootProfile?stats.bootProfile+' · ':'')+stats.protectionColumns+'+5 纠错 · '+stats.protectionGroups+' 组 · 笔画转灰 '+gray+'% · 保留区覆盖 '+stats.reservedSamples.toLocaleString('zh-CN')+' 点';
      }
      hint.title=stats.recoveryBytes?'青色含引导、原版和校验数据。可恢复能力受同组坏块分布限制。':slotBoot()?'自动寻找整段灰区存放启动文件。若与笔画重叠将停止导出。':'零遮挡统计只针对可绘区域。盘头保留 '+stats.metadataSectors+' 个扇区存放目录、索引和还原工具。';
      return;
    }
    const split=(s.format==='udf'||s.format.startsWith('hybrid')) && stats.extentCount!=null ?
      ' · 共 '+stats.extentCount.toLocaleString('zh-CN')+' 段' :
      stats.splitFiles>0 ? ' · '+stats.splitFiles+' 个文件分段' : '';
    if(view==='map') {
      hint.textContent='文件占用 '+bytes(2048*stats.placedSectors)+' · 覆盖非纯灰区域 '+bytes(2048*stats.changedSectors)+split;
      if(stats.extentCount!=null)hint.title='所有文件共占用 '+stats.extentCount+' 段';
      return;
    }
    const scale=stats.selectedScale ?? 1;
    const auto=(stats.strategy || s.strategy)==='auto';
    const selected=document.createElement('strong');
    selected.textContent=auto && scale!==1 ? '自动采用 '+Number((100*scale).toFixed(1))+'%' : '保持当前尺寸';
    const previous=coverage(stats.originalLostSamples,stats.originalMarkedSamples);
    const current=coverage(stats.lostSamples,stats.markedSamples);
    const compare=auto && scale!==1 && stats.originalLostSamples!=null;
    hint.replaceChildren(selected,' · 文件遮挡笔画 '+(compare ? previous+' → ' : '')+current,split);
    hint.title='按文件覆盖的黑白采样点占比计算。尺寸以实时设计为基准，自动优化也可能微调靠近盘心的图案。实际盘面明暗以实物为准。';
  }
  function refreshView() {
    pressed('[data-view]','view',view);
    canvas.classList.toggle('locked',view!=='live');
    const stats=result?.stats;
    const trials=Array.isArray(stats?.trials)?stats.trials.length:stats?.trials;
    $('trials').textContent=trials>1 ? '已比较 '+trials+' 种尺寸' : '';
    $('grayCapacity').hidden=stats?.largestGrayRun==null;
    $('recoveryRow').hidden=!stats?.recoveryBytes;
    $('recoveryBytes').parentElement.firstChild.nodeValue=['linux-live','guard-archive'].includes(s.format)?'纠错与补齐':'校验与备用索引';
    if(stats && slots()) {
      $('recoveryBytes').textContent=bytes(stats.recoveryBytes || 0);
      $('grayTotal').parentElement.firstChild.nodeValue='可用灰色空间';
      $('grayCapacity').title='可用灰区已扣除盘头和索引。精确排布统计计入校验开销。';
      $('grayRun').parentElement.firstChild.nodeValue='混合扇区数据';
      $('grayTotal').textContent=bytes(stats.grayBytes);
      $('grayRun').textContent=bytes(stats.mixedBytes);
      $('grayUsed').textContent=bytes(stats.fileBytes);
      $('grayFree').textContent=bytes(stats.grayBytes-stats.fileBytes-(stats.recoveryBytes || 0));
    } else if(stats) {
      $('grayCapacity').title='按排布前的原图灰区统计。';
      $('grayTotal').parentElement.firstChild.nodeValue='纯灰区域合计';
      $('grayRun').parentElement.firstChild.nodeValue='最大连续灰区';
      $('grayTotal').textContent=bytes(stats.graySectors*2048);
      $('grayRun').textContent=bytes(stats.largestGrayRun*2048);
      const inGray = stats.placedSectors - stats.changedSectors;
      $('grayUsed').textContent=bytes(inGray*2048);
      $('grayFree').textContent=bytes((stats.graySectors-inGray)*2048);
    }
    viewHint(stats);
    $('fileKey').hidden=view!=='map';
    for(const id of ['blackKey','grayKey','whiteKey']) {
      $(id).hidden=(id==='blackKey' && s.mode==='light')||(id==='whiteKey' && s.mode==='dark');
      $(id).lastElementChild.hidden=view!=='live';
    }
  }
  function edited(resetLive=true) {
    result=null;
    view='live';
    if(resetLive) live=null;
    notice(''); controls(); updateEditor(); refreshView(); schedule();
  }
  function createArt(n, count) {
    const c=document.createElement('canvas');
    c.width=c.height=n;
    const a=c.getContext('2d',{willReadFrequently:true});
    const {naturalWidth:w,naturalHeight:h}=image;
    const scale=n*s.zoom/(s.fit==='cover'?Math.min(w,h):Math.max(w,h));
    a.imageSmoothingQuality='high';
    a.drawImage(image,n*(.5+s.offsetX)-w*scale/2,n*(.5+s.offsetY)-h*scale/2,w*scale,h*scale);
    const pixels=a.getImageData(0,0,n,n), p=pixels.data;
    const low=s.mode==='light'?-1:s.low, high=s.mode==='dark'?256:s.high;
    const mid=n*.5, max2=mid*mid, min2=max2*(preset().inner/preset().outer)**2;
    let black=0,gray=0,white=0;
    for(let y=0,j=0;y<n;y++) {
      const dy=(y+.5-mid)**2;
      for(let x=0;x<n;x++,j+=4) {
        const luminance=.2126*p[j]+.7152*p[j+1]+.0722*p[j+2];
        const value=128+(luminance-128)*p[j+3]/255;
        const shade=value<low?0:value>high?255:128;
        p[j]=p[j+1]=p[j+2]=shade; p[j+3]=255;
        if(count) {
          const rr=dy+(x+.5-mid)**2;
          if(rr<min2 || rr>max2)continue;
          if(shade===0)black++;else if(shade===128)gray++;else white++;
        }
      }
    }
    if(count) {
      const sum=black+gray+white;
      [black,gray,white].forEach((v,i)=>{
        $((['black','gray','white'])[i]+'Key').lastElementChild.textContent=(100*v/sum).toFixed(1)+'%';
      });
    }
    a.putImageData(pixels,0,0);
    return c;
  }
  function schedule() {
    if(!frame)frame=requestAnimationFrame(paint);
  }
  function paint() {
    frame=0;
    if(!image || !canvas.width)return;
    if(!live)live=createArt(1024,true);
    const data=view==='live'?live:result?.[view] || live;
    const half=canvas.width/2;
    const outer=half*Math.min(.988,preset().outer/60),inner=outer*preset().inner/preset().outer;
    ctx.setTransform(1,0,0,1,0,0); ctx.clearRect(0,0,canvas.width,canvas.height);
    ctx.translate(half,half);
    const circle=(radius)=>{ctx.beginPath();ctx.arc(0,0,radius,0,2*Math.PI)};
    const fill=(r,color)=>{circle(r);ctx.fillStyle=color;ctx.fill()};
    const ring=(r,w,color)=>{circle(r);ctx.strokeStyle=color;ctx.lineWidth=w;ctx.stroke()};
    const metal=ctx.createLinearGradient(-half,-half,half,half);
    ['#646c79','#c7cdd8','#767d8b','#cdd3d8','#677280','#b1bbca','#606874'].forEach((v,i)=>metal.addColorStop(i/6,v));
    fill(half,metal);
    ring(half*.995,half*.003,'#c0c9d7'); ring(half*.982,half*.005,'#424855');
    ctx.save(); circle(outer);ctx.clip();
    ctx.fillStyle='#89919b';ctx.fillRect(-outer,-outer,outer*2,outer*2);
    ctx.drawImage(data,-outer,-outer,2*outer,2*outer);
    if(view==='live') {
      ctx.fillStyle='rgba(136,152,164,.18)';
      ctx.fillRect(-outer,-outer,outer*2,outer*2);
    }
    ctx.restore();
    fill(inner,metal); ring(inner,half*.004,'#424a53');
    fill(inner*.961,'#535c68'); ring(inner*.955,half*.004,'#bcc4cf');
    fill(inner*.923,metal); ring(inner*.768,half*.009,'#474f5a');
    fill(inner*.74,'#29313c'); ring(inner*.735,half*.004,'#868f9c');
    ctx.save();
    circle(half);ctx.clip();
    const glint=ctx.createLinearGradient(-half*.65,-half*.45,half*.71,half*.6);
    [[0,'#f5eeff00'],[.25,'#bfd9ff0c'],[.45,'#fcfeff14'],[.58,'#7597ad0e'],[1,'#f5eeff00']].forEach(([k,c])=>glint.addColorStop(k,c));
    ctx.fillStyle=glint;ctx.fillRect(-half,-half,half*2,half*2);
    ctx.restore();
    ring(half*.132,half*.009,'#929dad');
    ctx.globalCompositeOperation='destination-out';fill(half*.125,'#000');ctx.globalCompositeOperation='source-over';
  }
  function fitCanvas() {
    const edge=Math.min($('stage').clientWidth,$('stage').clientHeight);
    $('mount').style.width=$('mount').style.height=edge+'px';
    const res=Math.max(64,Math.min(2200,Math.ceil(edge*.92*window.devicePixelRatio*1.5)));
    canvas.width=canvas.height=res;
    schedule();
  }
  function loadImage(url) {
    return new Promise((resolve,reject)=>{
      const img=new Image();
      img.onload=()=>resolve(img);
      img.onerror=()=>reject(new Error('无法读取盘面图片，请尝试更换图片。'));
      if(url?.startsWith('data:image/'))img.src=url;
      else img.onerror();
    });
  }
  async function receive(data) {
    if(data.type==='progress'){
      progress(data.message,data.value);
      return;
    }
    const id=++stateId;
    if(data.type==='profiles') {
      presets=data.presets;
      s.preset=presets.length-data.count;
      $('preset').replaceChildren(...presets.map((p,i)=>new Option(p.name,i)));
      $('preset').value=s.preset;
      updateStorage();
      edited();
      notice('本次会话已载入 '+data.count+' 项 DVD 参数，已选中第一项。');
      return;
    }
    if(data.type==='state') {
      const changed=data.image!==source;
      const loaded=changed?await loadImage(data.image):image;
      if(id!==stateId)return;
      image=loaded;
      source=data.image;
      items=data.items || [];
      boot=data.boot || null;
      if(firstState)s.format=data.format || 'iso';
      if(firstState)s.fitInk=!!data.fitInk;
      firstState=false;
      presets=data.presets;
      $('preset').replaceChildren(...presets.map((p,i)=>new Option(p.name,i)));
      if(!presets[s.preset])s.preset=0;
      $('preset').value=s.preset;
      if(changed) {
        $('thumb').src=source;
        $('thumb').hidden=false;
        $('dimensions').textContent=image.naturalWidth+' × '+image.naturalHeight;
        $('loading').hidden=true;
      }
      $('filename').title=$('filename').textContent=data.name;
      updateFiles();
      idle();
      edited(changed);
      if(data.smoke && window.chrome?.webview) processArt("preview");
    } else if(data.type==='result') {
      progress('正在载入精确排布…',1,false);
      const [preview,map]=await Promise.all([loadImage(data.preview),loadImage(data.map)]);
      if(id!==stateId)return;
      result={preview,map,stats:data.stats};
      view='preview';
      idle();
      refreshView();
      schedule();
      if(data.path)notice('镜像、预览、落点图及排布记录已保存 · '+data.path,false,true);
      if(data.stats.changedSectors>0)
        $('status').textContent='文件占用了 '+bytes(data.stats.changedSectors*2048)+' 非纯灰区域，详见文件落点';
    } else if(data.type==='restored') {
      idle();
      notice((data.backup?'已使用备用索引 · ':'')+(data.repaired?'执行 '+data.repaired+' 次纠错 · ':'')+'已还原并核对 SHA-256 · '+data.path,false,true);
    } else if(data.type==='error') {
      fail(data.message);
    } else if(data.type==='cancelled') {
      idle();
      $('status').textContent='操作已取消';
    }
  }
  window.receive=data=>receive(data).catch(error=>fail(error.message));
  function processArt(action) {
    if(!canPlan())return;
    notice('');
    progress('正在生成 4096 × 4096 盘面…',0,false);
    requestAnimationFrame(()=>setTimeout(()=>{
      try {
        const art=createArt(4096,false);
        const artwork=art.toDataURL('image/png');
        art.width=art.height=1;
        if(!artwork.startsWith('data:image/png;base64,'))throw new Error('生成盘面失败，请检查可用内存。');
        progress(action==='export'?'选择镜像保存位置…':'正在计算文件落点…');
        const settings={...s, fitInk:slots() && s.fitInk, multiExtent:isoMode() && s.multiExtent, label:bootMode()?defaults.label:s.label};
        post(action,{settings,artwork});
      } catch(error) {
        fail(error.message);
      }
    },0));
  }
  for(const id of ['image','sample','files','clear','reveal','folderAdd','boot'])
    $(id).onclick=()=>post(id==='folderAdd'?'folder':id);
  $('restore').onclick=()=>{ progress('选择归档和还原位置…'); post('restore'); };
  $('plan').onclick=()=>processArt('preview');
  $('export').onclick=()=>processArt('export');
  $('dismiss').onclick=()=>notice('');
  $('cancel').onclick=()=>{
    $('cancel').disabled=true;
    $('status').textContent='正在取消…';
    post('cancel');
  };
  $('label').oninput=e=>{
    const c=e.target, pos=c.selectionStart;
    c.value=c.value.toUpperCase();
    c.setSelectionRange(pos,pos);
    s.label=c.value;
    edited(false);
  };
  $('profiles').onclick=()=>post('profiles');
  $('preset').onchange=e=>{
    s.preset=Number(e.target.value);
    updateStorage();
    edited();
  };
  $('format').onchange=e=>{
    s.format=e.target.value;
    updateFiles();
    edited(false);
  };
  $('autoGray').onchange=e=>{
    s.autoGray=e.target.checked;
    edited(false);
  };
  $('fitInk').onchange=e=>{
    s.fitInk=e.target.checked;
    edited(false);
  };
  $('multiExtent').onchange=e=>{
    s.multiExtent=e.target.checked;
    edited(false);
  };
  for(const id of ['low','high','zoom']) {
    $(id).oninput=e=>{
      s[id]=Number(e.target.value)/(id==='zoom'?100:1);
      edited();
    };
  }
  for(const [key,property] of [['tone','mode'],['fit','fit'],['strategy','strategy']]) {
    for(const b of all('[data-'+key+']'))b.onclick=()=>{
      if(s[property]===b.dataset[key])return;
      s[property]=b.dataset[key];
      edited(key!=='strategy');
    };
  }
  for(const b of all('[data-view]'))b.onclick=()=>{
    view=b.dataset.view;
    refreshView();
    schedule();
  };
  $('reset').onclick=()=>{
    s.zoom=1;
    s.offsetX=s.offsetY=0;
    s.fit=defaults.fit;
    edited();
  };
  function move(x,y) {
    s.offsetX=clamp(x,-.5,.5);
    s.offsetY=clamp(y,-.5,.5);
    edited();
  }
  const movable=()=>image && !busy && view==='live';
  canvas.onpointerdown=e=>{
    if(!movable() || e.button!==0 || drag)return;
    const diameter=canvas.getBoundingClientRect().width*preset().outer/60;
    drag={id:e.pointerId,x:e.clientX,y:e.clientY,ox:s.offsetX,oy:s.offsetY,diameter};
    canvas.setPointerCapture(e.pointerId);
    document.body.classList.add('drag');
  };
  canvas.onpointermove=e=>{
    if(!movable() || drag?.id!==e.pointerId)return;
    move(drag.ox+(e.clientX-drag.x)/drag.diameter,drag.oy+(e.clientY-drag.y)/drag.diameter);
  };
  canvas.onlostpointercapture=canvas.onpointerup=canvas.onpointercancel=e=>{
    if(drag?.id!==e.pointerId)return;
    document.body.classList.remove('drag');
    drag=null;
  };
  canvas.onkeydown=e=>{
    const step=e.shiftKey ? .01 : .001;
    const delta={ArrowUp:[0,-step],ArrowRight:[step,0],ArrowLeft:[-step,0],ArrowDown:[0,step]}[e.key];
    if(!movable() || !delta)return;
    e.preventDefault();
    move(s.offsetX+delta[0],s.offsetY+delta[1]);
  };
  canvas.addEventListener('wheel',e=>{
    if(!movable() || !e.deltaY)return;
    e.preventDefault();
    s.zoom=clamp(Math.round(s.zoom*100)-Math.sign(e.deltaY)*(e.shiftKey?1:5),25,400)/100;
    edited();
  },{passive:false});
  new ResizeObserver(fitCanvas).observe($('stage'));
  fitCanvas();
  updateEditor();
  refreshView();
  controls();
  if(window.chrome?.webview) {
    $('format').querySelector('[value="linux-live"]').remove();
    window.chrome.webview.addEventListener('message',e=>window.receive(e.data));
  }
  post('ready');
})();
