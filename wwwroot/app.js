'use strict';

/* 115us 风格的桌面工作区前端。
   布局：顶栏(账号/角色下拉) → 工作区头 → 角色信息条 → 标签页。
   数据全部来自 /api/v3/*（与浏览器版同源接口），写入走同一条 GmService90 路径。 */

var state = {
  accounts: [], account: '', accountName: '', chars: [],
  character: null, bag: [], summary: {}, cera: 0,
  tab: 'stats', overview: null,
  filters: null, types: [], jobs: null,
  tryItems: [],    // 时装搭配的试穿清单 [{id, name}]，多部位可同时生效
  professions: null,   // PVF 职业表缓存（/api/v3/professions），转职/觉醒下拉用
  search: {}   // 每个发放页签独立的搜索状态
};

// 品级配色（普通白/高级蓝/稀有紫/神器粉/史诗黄/传说橙）
// 0 普通(白) 1 高级(蓝) 2 稀有(紫) 3 神器(粉) 4 史诗(金黄) 5 勇者(棕红，官方 chronicle 色) 6 传说(橙黄)
var RARITY_COLORS = ['#cfd6e4', '#6fc3ff', '#b07cf5', '#ff8fd0', '#ffd24a', '#96402e', '#ffab33'];

// 发放页签的预设类型（传给 /api/v3/items 的 types=，空 = 不过滤）
var GRANT_TABS = {
  'grant-equip':  { types: 'weapon,armor,accessory,special', slot: true,  typeFilter: false, hint: '武器 / 防具 / 首饰 / 特殊装备' },
  'grant-item':   { types: '',                               slot: false, typeFilter: true,  hint: '消耗品 / 材料 / 其它全部物品' },
  // 宠物页签：不再按等级筛，改为按「宠物 / 宠物装备红蓝绿 / 道具」五类分组（另有「全部」复位）。
  'grant-pet':    { types: 'pet,pet-equipment',              slot: false, typeFilter: true,  levelFilter: false,
                    typeChips: [
                      { label: '全部',          types: 'pet,pet-equipment' },
                      { label: '宠物',          types: 'pet-body' },
                      { label: '宠物装备(红)',  types: 'pet-red' },
                      { label: '宠物装备(蓝)',  types: 'pet-blue' },
                      { label: '宠物装备(绿)',  types: 'pet-green' },
                      { label: '道具',          types: 'pet-prop' }
                    ],
                    hint: '宠物 / 宠物装备（红蓝绿）/ 道具' },
  'grant-avatar': { types: 'avatar',                         slot: false, typeFilter: false, avatarSlots: true, levelFilter: false, hint: '装扮（点「试穿」先看上身效果）' }
};

// 可强化 / 增幅的部位白名单：武器、防具五件、首饰三件、辅助装备 / 魔法石 / 耳环。
// 与后端 GmService90.IsUpgradableType 保持一致；时装、宠物、宠物装备、称号不在其中。
var ENHANCE_TYPES = ['[weapon]', '[coat]', '[pants]', '[shoulder]', '[waist]', '[shoes]',
  '[wrist]', '[amulet]', '[ring]', '[support]', '[magic stone]', '[earring]'];
// 增幅属性编码（写进装备行 raw+0x13）：1=体力 2=精神 3=力量 4=智力
var AMPLIFY_TYPES = [[3, '力量'], [4, '智力'], [1, '体力'], [2, '精神']];
var ENH_MAX_LEVEL = 31;
var ENH_DEFAULT_LEVEL = 10;
// 锻造（写进装备行 raw+0x35）只对武器生效，等级 0-8；与后端 GmService90.BuildRaw 一致。
var FORGE_MAX_LEVEL = 8;

function el(id) { return document.getElementById(id); }
function esc(s) {
  return String(s === null || s === undefined ? '' : s)
    .replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; });
}
function num(v) { var n = Number(v); return isFinite(n) ? n : 0; }

// ---------- 本地持久化（账号 / 角色选择，重开工具不用再选一次） ----------
var LS_ACCOUNT = 'gmtool.account';
var LS_CHARACTER = 'gmtool.character';

function readStored(key) {
  try { return localStorage.getItem(key) || ''; } catch (e) { return ''; }
}
function writeStored(key, value) {
  try {
    if (value) localStorage.setItem(key, value);
    else localStorage.removeItem(key);
  } catch (e) { /* 无痕 / 禁用存储时静默降级 */ }
}

// 左侧菜单的标题文案
var TAB_META = {
  'stats':        { title: '角色属性', sub: '等级 / 金币 / 点券 / 技能点 / 职业进阶' },
  'bag':          { title: '背包装备', sub: '已穿戴外观、装备栏与全部物品' },
  'grant-equip':  { title: '装备发放', sub: '武器 / 防具 / 首饰 / 特殊装备' },
  'grant-item':   { title: '物品发放', sub: '消耗品 / 材料 / 其它物品' },
  'grant-pet':    { title: '宠物发放', sub: '宠物 / 宠物装备（红蓝绿）/ 道具' },
  'grant-avatar': { title: '时装搭配', sub: '装扮筛选与上身试穿预览' },
  'history':      { title: '操作记录', sub: '按账号查看最近的 GM 操作' },
  'settings':     { title: '设置', sub: 'NPK 资源、PVF 索引与数据库连接' }
};

function renderHeadMeta() {
  var meta = TAB_META[state.tab] || TAB_META.stats;
  var title = el('pageTitle');
  var sub = el('pageSub');
  if (title) title.textContent = meta.title;
  if (sub) sub.textContent = meta.sub;
}

function api(path, options) {
  options = options || {};
  if (options.body) {
    options.headers = { 'Content-Type': 'application/json' };
    options.body = JSON.stringify(options.body);
  }
  return fetch(path, options).then(function (response) {
    return response.json().then(function (payload) {
      if (!response.ok || payload.success === false) throw new Error(payload.error || ('HTTP ' + response.status));
      return payload;
    });
  });
}

// ---------- 顶栏 / 概览 ----------

function loadOverview() {
  return api('/api/v3/overview').then(function (data) {
    state.overview = data;
    state.accounts = data.accounts || [];
    var select = el('account');
    // 当前内存里的选择优先，其次是上次存在本机的账号
    var keep = state.account || readStored(LS_ACCOUNT);
    var found = state.accounts.filter(function (account) { return account.id === keep; })[0];
    if (!found) keep = '';
    state.account = keep;
    state.accountName = found ? found.username : '';
    select.innerHTML = '<option value="">请选择账号</option>' + state.accounts.map(function (account) {
      return '<option value="' + esc(account.id) + '"' + (account.id === keep ? ' selected' : '') + '>' +
        esc(account.username) + '</option>';
    }).join('');
    el('meta').innerHTML = '物品索引 <b>' + data.items + '</b> 件 · 等级上限 ' + data.grade_cap +
      ' · ' + esc(String(data.root || '').replace(/\s*\(via [^)]*\)/g, '').split(' via ')[0]);
    return data;
  }).catch(function (error) {
    el('meta').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
    el('charbar').innerHTML = '<span class="warn">连接不上本机服务端（MySQL 3306）。请先启动服务端，再点「重新连接」。</span>';
    throw error;
  });
}

function loadCharacters() {
  if (!state.account) { renderCharacterSelect(); return; }
  api('/api/v3/characters?account=' + encodeURIComponent(state.account)).then(function (data) {
    state.cera = data.cera;
    state.chars = data.characters || [];
    // 优先保留当前选中的角色，其次恢复上次记住的那个
    var wanted = (state.character && state.character.id) || readStored(LS_CHARACTER);
    renderCharacterSelect(wanted);
  }).catch(function (error) {
    el('character').innerHTML = '<option value="">' + esc(error.message) + '</option>';
  });
}

function renderCharacterSelect(pickId) {
  var select = el('character');
  var keep = pickId && state.chars.some(function (character) { return character.id === pickId; }) ? pickId : '';
  select.innerHTML = '<option value="">请选择角色</option>' + state.chars.map(function (character) {
    return '<option value="' + esc(character.id) + '"' + (character.id === keep ? ' selected' : '') + '>' +
      esc(character.name) + ' · Lv.' + character.level + ' · ' + esc(character.className) + '</option>';
  }).join('') || '<option value="">该账号还没有角色</option>';
  select.value = keep;
  if (keep) {
    loadCharacter(keep);
  } else if (!state.chars.length) {
    state.character = null; state.bag = []; state.summary = {};
    renderCharbar(); renderView();
  }
}

function loadCharacter(id) {
  if (!id) {
    state.character = null; state.bag = []; state.summary = {};
    writeStored(LS_CHARACTER, '');
    renderCharbar(); renderView();
    return;
  }
  api('/api/v3/character?id=' + encodeURIComponent(id)).then(function (data) {
    state.character = data.character;
    state.bag = data.bag || [];
    state.summary = data.summary || {};
    state.cera = data.cera;
    state.account = data.account;
    state.tryItems = [];   // 换角色后试穿清单作废
    // 记住这次选择的账号 / 角色
    writeStored(LS_ACCOUNT, state.account);
    writeStored(LS_CHARACTER, id);
    renderCharbar(); renderView();
  }).catch(function (error) {
    el('charbar').innerHTML = '<span class="warn">' + esc(error.message) + '</span>';
  });
}

function renderCharbar() {
  var box = el('charbar');
  if (!state.character) {
    box.textContent = '尚未选择角色';
    return;
  }
  var character = state.character;
  box.innerHTML = '<span class="name">' + esc(character.name) + '</span>' +
    (state.accountName ? '<span class="tag">账号 ' + esc(state.accountName) + '</span>' : '') +
    '<span class="pill">' + esc(character.className) + '</span>' +
    '<span class="pill">Lv.' + character.level + '</span>' +
    '<span class="pill">金币 ' + character.gold + '</span>' +
    '<span class="pill">点券 ' + state.cera + '</span>' +
    '<span class="pill">背包 ' + state.bag.length + ' 行</span>' +
    '<span class="tag">ID ' + esc(character.id) + '</span>';
}

// ---------- 标签页 ----------

el('tabs').addEventListener('click', function (event) {
  var button = event.target.closest('button[data-tab]');
  if (!button) return;
  // 时装搭配不再默认按角色自身职业筛：每次进入都把职业筛选清空（默认「全部职业」）。
  if (button.dataset.tab === 'grant-avatar') searchState('grant-avatar').job = '';
  state.tab = button.dataset.tab;
  Array.prototype.forEach.call(el('tabs').querySelectorAll('button[data-tab]'), function (node) {
    node.classList.toggle('active', node === button);
  });
  renderHeadMeta();
  renderView();
  // 切页签时内容区回到顶部（只有内容区滚动，顶栏与菜单不动）
  var main = document.querySelector('main');
  if (main) main.scrollTop = 0;
});

function renderView() {
  var view = el('view');
  if (state.overview && state.overview.items === 0) {
    view.innerHTML = '<div class="card"><h3>物品索引尚未构建</h3>' +
      '<div class="desc">搜索会返回 0 条。点击下面的按钮开始全量扫描 PVF（约 1-3 分钟，完成后自动缓存）。</div>' +
      '<div class="btnrow"><button id="buildIndex">构建物品索引</button><span class="hint" id="buildHint"></span></div></div>' +
      '<div id="tabview"></div>';
    el('buildIndex').onclick = buildIndex;
  } else {
    view.innerHTML = '<div id="tabview"></div>';
  }
  renderTab();
}

function buildIndex() {
  el('buildIndex').disabled = true;
  el('buildHint').textContent = '已开始，正在后台扫描 PVF…';
  api('/api/pvf/build-name-index', { method: 'POST' }).then(function () {
    var timer = setInterval(function () {
      api('/api/v3/types').then(function (data) {
        if (!data.ready) return;
        clearInterval(timer);
        el('buildHint').innerHTML = '<span class="ok">构建完成。</span>';
        loadOverview().then(function () { renderView(); }).catch(function () { });
      }).catch(function () { /* 继续等 */ });
    }, 4000);
  }).catch(function (error) {
    el('buildHint').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
    el('buildIndex').disabled = false;
  });
}

function renderTab() {
  if (state.tab !== 'settings') stopSettingsPoll();
  if (state.tab === 'stats') return renderStats();
  if (state.tab === 'bag') return renderBag();
  if (state.tab === 'history') return renderHistory();
  if (state.tab === 'settings') return renderSettings();
  return renderGrant();
}

// ---------- 角色属性 ----------

function renderStats() {
  var view = el('tabview');
  var character = state.character;
  var summary = state.summary || {};

  // ex_equip_slot_stat 位图：0x01 辅助装备栏 / 0x02 魔法石栏 / 0x10 耳环栏
  var exMask = character ? (Number(character.ex_equip_slot) || 0) : 0;
  var exBtn = function (id, bit, label) {
    var on = (exMask & bit) !== 0;
    return '<button class="ghost mini" id="' + id + '"' + (on ? ' disabled' : '') + '>' +
      (on ? label + '已开启' : '开启' + label) + '</button>';
  };

  var advanced =
    '<div class="card"><h3>角色进阶</h3>' +
      '<div class="adv-row">' +
        '<span class="adv-cell"><label>职业</label><select id="advJob"></select></span>' +
        '<span class="adv-cell"><label>转职</label><select id="advBranch"></select></span>' +
        '<span class="adv-cell"><label>觉醒</label><select id="advAwaken"></select></span>' +
        '<button id="advApply" title="写入 dnf_characters 的 job 与 grow_type，并按 PVF 授技表初始化自动学习技能">应用</button>' +
        '<button class="ghost mini" id="advSync" title="只补授当前职业的自动学习技能，不删已学技能、不消耗 SP">补授技能</button>' +
        '<span class="hint" id="advMsg"></span>' +
      '</div>' +
      '<div class="hint">数据来自 PVF character/character.lst。转职 / 觉醒后会按 PVF 的授技表自动写入「自动学习」技能' +
        '（一觉 / 二觉的主动与被动就是这样来的）；同分支升觉醒只补不删，转职则按新分支重建并把剩余 SP 恢复为总点数。在线角色需重新选角才生效。</div>' +
      '<div class="btnrow" style="margin-top:10px">' +
        exBtn('exSupport', 0x01, '辅助装备栏') +
        exBtn('exMagic', 0x02, '魔法石装备栏') +
        exBtn('exEarring', 0x10, '耳环装备栏') +
        '<span class="hint" id="exMsg"></span>' +
      '</div>' +
    '</div>';

  if (!character) {
    view.innerHTML = advanced +
      '<div class="card"><div class="empty">请先在顶栏选择账号和角色。</div></div>';
    return;
  }

  view.innerHTML = advanced +
    '<div class="grid">' +
      '<div class="card"><h3>角色等级</h3>' +
        '<div class="desc">按输入的数值调整当前角色等级。</div>' +
        '<div class="now">' + character.level + ' <span class="tag">当前等级（上限 ' + (summary.level_cap || 0) + '）</span></div>' +
        '<div class="field"><label>等级</label><input id="lv" type="number" min="1" max="' + (summary.level_cap || 0) + '" value="' + character.level + '">' +
          '<button class="mini" id="saveLv">保存等级</button></div>' +
        '<div class="hint" id="lvMsg"></div>' +
      '</div>' +
      '<div class="card"><h3>角色金币</h3>' +
        '<div class="desc">为当前角色增加金币（负数即扣减），账号点券不受影响。</div>' +
        '<div class="now">' + character.gold + ' <span class="tag">当前金币</span></div>' +
        '<div class="field"><label>金币</label><input id="gold" type="number" value="0">' +
          '<button class="mini" id="saveGold">保存金币</button></div>' +
        '<div class="hint" id="goldMsg"></div>' +
      '</div>' +
      '<div class="card"><h3>账号点券</h3>' +
        '<div class="desc">同一账号所有角色共享余额，可正可负。</div>' +
        '<div class="now">' + state.cera + ' <span class="tag">当前点券</span></div>' +
        '<div class="field"><label>点券</label><input id="cera" type="number" value="0">' +
          '<button class="mini" id="saveCera">保存点券</button></div>' +
        '<div class="hint" id="ceraMsg"></div>' +
      '</div>' +
    '</div>' +
    '<div class="card" style="margin-top:14px"><h3>技能点 SP / TP</h3>' +
      '<div class="desc">直接写入总技能点与总 TP（当前 ' + (summary.skill_points || [0, 0]).join(' / ') + ' SP · ' +
        (summary.technique_points || [0, 0]).join(' / ') + ' TP）。</div>' +
      '<div class="field"><label>SP</label><input id="spInput" type="number" min="0" value="' + ((summary.skill_points || [0, 0])[0]) + '">' +
        '<label>TP</label><input id="tpInput" type="number" min="0" value="' + ((summary.technique_points || [0, 0])[0]) + '">' +
        '<button class="mini" id="saveSp">保存技能点</button><span class="hint" id="spMsg"></span></div>' +
    '</div>';

  el('saveLv').onclick = function () {
    var level = num(el('lv').value);
    if (level < 1) { el('lvMsg').innerHTML = '<span class="err">等级必须大于 0</span>'; return; }
    var cap = summary.level_cap || 0;
    if (cap > 0 && level > cap) {
      el('lvMsg').innerHTML = '<span class="err">等级上限是 ' + cap + '，不能设为 ' + level + '</span>';
      return;
    }
    el('lvMsg').textContent = '写入中…';
    api('/api/v3/level', {
      method: 'POST',
      body: { account: state.account, character: character.id, level: level, reason: 'GM 调整等级' }
    }).then(function (data) {
      el('lvMsg').innerHTML = '<span class="ok">' + esc(data.message) + '</span>';
      loadCharacter(character.id);
    }).catch(function (error) { el('lvMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>'; });
  };

  el('saveGold').onclick = function () {
    var amount = num(el('gold').value);
    if (!amount) { el('goldMsg').innerHTML = '<span class="err">请输入要增加的金币（可为负）</span>'; return; }
    el('goldMsg').textContent = '写入中…';
    api('/api/v3/grant', {
      method: 'POST',
      body: { account: state.account, character: character.id, gold: amount, reason: 'GM 调整金币' }
    }).then(function (data) {
      el('goldMsg').innerHTML = '<span class="ok">' + esc(data.message) + '</span>';
      el('gold').value = 0;
      loadCharacter(character.id);
    }).catch(function (error) { el('goldMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>'; });
  };

  el('saveCera').onclick = function () {
    var amount = num(el('cera').value);
    if (!amount) { el('ceraMsg').innerHTML = '<span class="err">请输入要增减的点券</span>'; return; }
    el('ceraMsg').textContent = '写入中…';
    api('/api/v3/grant', {
      method: 'POST',
      body: { account: state.account, character: '', cera: amount, reason: 'GM 调整点券' }
    }).then(function (data) {
      el('ceraMsg').innerHTML = '<span class="ok">' + esc(data.message) + '</span>';
      el('cera').value = 0;
      loadCharacter(character.id);
    }).catch(function (error) { el('ceraMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>'; });
  };

  el('saveSp').onclick = function () {
    var sp = el('spInput').value === '' ? null : num(el('spInput').value);
    var tp = el('tpInput').value === '' ? null : num(el('tpInput').value);
    el('spMsg').textContent = '写入中…';
    api('/api/v3/sp', {
      method: 'POST',
      body: { character: character.id, sp: sp, tp: tp }
    }).then(function (data) {
      el('spMsg').innerHTML = '<span class="ok">' + esc(data.message) + '</span>';
      loadCharacter(character.id);
    }).catch(function (error) { el('spMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>'; });
  };

  bindAdvance(character);
  bindExSlots(character);
}

// ---------- 角色进阶：转职 / 觉醒、额外装备栏 ----------

// PVF 解析出来的属性名既有 camelCase（Results.Json 默认序列化）也可能有 PascalCase，
// 这里做一次兼容取值，避免换序列化器时整块下拉框变空。
function advField(obj, name) {
  if (!obj) return undefined;
  if (obj[name] !== undefined) return obj[name];
  var pascal = name.charAt(0).toUpperCase() + name.slice(1);
  if (obj[pascal] !== undefined) return obj[pascal];
  var snake = name.replace(/[A-Z]/g, function (c) { return '_' + c.toLowerCase(); });
  return obj[snake];
}

function loadProfessions() {
  if (state.professions) return Promise.resolve(state.professions);
  return api('/api/v3/professions').then(function (data) {
    state.professions = (data && data.jobs) || [];
    return state.professions;
  });
}

function bindAdvance(character) {
  var jobSel = el('advJob');
  if (!jobSel) return;
  jobSel.disabled = true;
  el('advBranch').disabled = true;
  el('advAwaken').disabled = true;

  loadProfessions().then(function (jobs) {
    if (!jobs.length) {
      el('advMsg').innerHTML = '<span class="err">PVF 职业表为空（character/character.lst 未解析出来），无法改职业。</span>';
      return;
    }
    var curJob = Number(character.job) || 0;
    var curGrow = Number(character.profession) || 0;
    var hasCurJob = jobs.some(function (j) { return Number(advField(j, 'job')) === curJob; });

    jobSel.innerHTML = jobs.map(function (j) {
      return '<option value="' + advField(j, 'job') + '">' +
        esc(advField(j, 'name') || ('Job ' + advField(j, 'job'))) +
        ' (job=' + advField(j, 'job') + ')</option>';
    }).join('') + (hasCurJob ? '' : '<option value="' + curJob + '">当前职业 (job=' + curJob + ')</option>');

    jobSel.value = String(curJob);
    jobSel.disabled = false;
    el('advBranch').disabled = false;
    el('advAwaken').disabled = false;

    fillBranches(character);
    jobSel.onchange = function () { fillBranches(character); };
    el('advBranch').onchange = function () { fillAwakenings(character); };

    el('advSync').onclick = function () {
      el('advMsg').textContent = '补授中…';
      api('/api/v3/skills/sync', {
        method: 'POST',
        body: { account: state.account, character: character.id }
      }).then(function (data) {
        var sync = (data.result && data.result.skill_sync) || data.result && data.result.skillSync || {};
        var changed = sync.changed != null ? sync.changed : (sync.Changed != null ? sync.Changed : 0);
        el('advMsg').innerHTML = '<span class="ok">' + esc(data.message || '已补授') +
          (changed ? '（新增 / 提升 ' + changed + ' 条）' : '（技能已齐，无需改动）') + '</span>';
        loadCharacter(character.id);
      }).catch(function (error) {
        el('advMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
      });
    };

    el('advApply').onclick = function () {
      var job = Number(jobSel.value);
      var branch = Number(el('advBranch').value);
      var grow = Number(el('advAwaken').value);
      if (!isFinite(grow)) { el('advMsg').innerHTML = '<span class="err">请选择觉醒阶段</span>'; return; }
      el('advMsg').textContent = '写入中…';
      api('/api/v3/advance', {
        method: 'POST',
        body: { account: state.account, character: character.id, job: job, growType: grow }
      }).then(function (data) {
        el('advMsg').innerHTML = '<span class="ok">' + esc(data.message || '已写入') + '</span>';
        loadCharacter(character.id);
      }).catch(function (error) {
        el('advMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
      });
    };
  }).catch(function (error) {
    el('advMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
  });
}

function fillBranches(character) {
  var jobs = state.professions || [];
  var jobVal = String(el('advJob').value);
  var job = jobs.filter(function (j) { return String(advField(j, 'job')) === jobVal; })[0];
  var branches = (job && advField(job, 'branches')) || [];
  var curGrow = Number(character.profession) || 0;
  var curBranch = String(Number(character.job)) === jobVal ? (curGrow & 0x0f) : 0;

  el('advBranch').innerHTML = branches.map(function (b) {
    return '<option value="' + advField(b, 'branch') + '">' +
      esc(advField(b, 'name') || ('分支 ' + advField(b, 'branch'))) + '</option>';
  }).join('');

  if (branches.some(function (b) { return Number(advField(b, 'branch')) === curBranch; }))
    el('advBranch').value = String(curBranch);

  fillAwakenings(character);
}

function fillAwakenings(character) {
  var jobs = state.professions || [];
  var jobVal = String(el('advJob').value);
  var branchVal = String(el('advBranch').value);
  var job = jobs.filter(function (j) { return String(advField(j, 'job')) === jobVal; })[0];
  var branches = (job && advField(job, 'branches')) || [];
  var branch = branches.filter(function (b) { return String(advField(b, 'branch')) === branchVal; })[0];
  var stages = (branch && advField(branch, 'awakenings')) || [];
  var curGrow = Number(character.profession) || 0;
  var sameJob = String(Number(character.job)) === jobVal;
  var curStage = sameJob && String(curGrow & 0x0f) === branchVal ? ((curGrow >> 4) & 0x0f) : 0;

  el('advAwaken').innerHTML = stages.map(function (s) {
    var grow = advField(s, 'growType');
    return '<option value="' + grow + '">' + esc(advField(s, 'name') || ('觉醒 ' + advField(s, 'stage'))) +
      ' (grow_type=' + grow + ')</option>';
  }).join('');

  var hit = stages.filter(function (s) { return Number(advField(s, 'stage')) === curStage; })[0];
  if (hit) el('advAwaken').value = String(advField(hit, 'growType'));
}

function bindExSlots(character) {
  var slots = [
    ['exSupport', 'support', '辅助装备栏'],
    ['exMagic', 'magic_stone', '魔法石装备栏'],
    ['exEarring', 'earring', '耳环装备栏'],
  ];
  slots.forEach(function (entry) {
    var button = el(entry[0]);
    if (!button || button.disabled) return;
    button.onclick = function () {
      el('exMsg').textContent = '写入中…';
      api('/api/v3/ex-slots', { method: 'POST', body: { character: character.id, slot: entry[1] } })
        .then(function (data) {
          el('exMsg').innerHTML = '<span class="ok">' + esc(entry[2]) + '已开启</span>';
          loadCharacter(character.id);
        })
        .catch(function (error) {
          el('exMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
        });
    };
  });
}


// ---------- 背包装备（外观预览 + 图标物品栏） ----------

// 物品类型 → 栏位归类（依据 PVF 的 [type] 标签关键词）
var BAG_KIND_RULES = [
  { key: 'avatar', label: '装扮', test: function (t) { return /avatar\]/i.test(t); } },
  { key: 'equip', label: '装备', test: function (t) {
      return /(weapon|coat|pants|shoes|belt|shoulder|necklace|bracelet|ring|support|magicstone|earring)\]/i.test(t); } },
  { key: 'pet', label: '宠物', test: function (t) { return /pet\]/i.test(t); } },
];

function bagKind(item) {
  var label = item.type_label || '';
  for (var i = 0; i < BAG_KIND_RULES.length; i++) {
    if (BAG_KIND_RULES[i].test(label)) return BAG_KIND_RULES[i];
  }
  return { key: 'other', label: '其他' };
}

function itemIconImg(id, cls, tip) {
  return '<img class="' + cls + '" loading="lazy" alt=""' + (tip ? ' data-tip-id="' + id + '"' : '') +
    ' src="/api/v3/items/' + id + '/icon" onerror="this.classList.add(\'broken\')">';
}

function slotRow(item, kindLabel) {
  return '<div class="slotrow" title="' + esc(item.name || ('ID ' + item.item_id)) + '">' +
    itemIconImg(item.item_id, 'ic', true) +
    '<span class="slotname r' + (item.rarity || 0) + '">' + esc(item.name || '未命名') + '</span>' +
    '<span class="tag">' + esc(kindLabel || item.slot_label || '') + '</span></div>';
}

function renderBag() {
  var view = el('tabview');
  if (!state.character) {
    view.innerHTML = '<div class="card"><div class="empty">请先在顶栏选择账号和角色。</div></div>';
    return;
  }
  view.innerHTML =
    '<div class="visual-row">' +
      '<div class="card slotbox"><h3>装备</h3><div class="slotlist" id="wearSlots">载入中…</div></div>' +
      '<div class="card portraitbox"><h3>外观预览</h3>' +
        '<div class="portraitwrap" id="portraitWrap"><div class="hint">渲染中…</div></div>' +
        '<div class="hint" id="portraitInfo"></div>' +
      '</div>' +
      '<div class="card slotbox"><h3>装扮</h3><div class="slotlist" id="avatarSlots">载入中…</div></div>' +
    '</div>' +
    '<div class="card"><h3 class="cardhead">物品栏 <span class="pill" id="bagCount"></span>' +
      '<span class="cardtools">' +
        '<span class="fbar" id="bagKinds"></span>' +
        '<button class="mini" id="bagRefresh">刷新</button>' +
        '<button class="danger mini" id="bagClear">清空背包</button>' +
      '</span></h3>' +
      '<div class="bag-panel">' +
        '<div class="bag-grid" id="bagGrid"></div>' +
        '<div class="bag-detail" id="bagDetail"><div class="empty">选择一个物品查看详情</div></div>' +
      '</div>' +
      '<div class="hint" id="bagMsg">删除/清空立即写库；在线角色需要重新选择角色才能看到变化。</div></div>';

  el('bagRefresh').onclick = function () { loadCharacter(state.character.id); };
  el('bagClear').onclick = function () {
    if (!confirm('确定清空 ' + state.character.name + ' 的整个背包（含未穿戴装备）？此操作不可恢复。')) return;
    el('bagMsg').textContent = '清空中…';
    api('/api/v3/bag-clear', { method: 'POST', body: { character: state.character.id } })
      .then(function () { loadCharacter(state.character.id); })
      .catch(function (error) { el('bagMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>'; });
  };
  renderBagGrid('');
  loadVisuals();
}

function renderBagGrid(kind) {
  var grid = el('bagGrid');
  if (!grid) return;
  var items = state.bag.filter(function (item) {
    if (!kind) return true;
    return bagKind(item).key === kind;
  });
  el('bagCount').textContent = items.length + ' / ' + state.bag.length + ' 行';
  renderBagKinds(kind);

  grid.innerHTML = items.map(function (item, index) {
    return '<div class="bag-cell r' + (item.rarity || 0) + '" data-bag="' + state.bag.indexOf(item) + '" ' +
      'title="' + esc(item.name || '') + '">' +
      itemIconImg(item.template, 'bagic', true) +
      (item.count > 1 ? '<span class="cnt">' + item.count + '</span>' : '') +
      (item.worn ? '<span class="worn">穿</span>' : '') +
      '</div>';
  }).join('') || '<div class="empty">背包是空的。</div>';

  Array.prototype.forEach.call(grid.querySelectorAll('.bag-cell'), function (cell) {
    cell.onclick = function () { showBagDetail(state.bag[parseInt(cell.dataset.bag, 10)]); };
  });
}

// 物品栏筛选：下拉勾选（全部 / 装扮 / 装备 / 宠物 / 其他），跟在物品栏标题行里。
function renderBagKinds(kind) {
  var box = el('bagKinds');
  if (!box) return;
  var counts = {};
  state.bag.forEach(function (item) {
    var key = bagKind(item).key;
    counts[key] = (counts[key] || 0) + 1;
  });
  var options = [{ value: '', label: '全部类型', count: state.bag.length }];
  BAG_KIND_RULES.forEach(function (rule) {
    options.push({ value: rule.key, label: rule.label, count: counts[rule.key] || 0 });
  });
  options.push({ value: 'other', label: '其他', count: counts.other || 0 });
  var drops = [{ key: 'kind', label: '筛选', value: kind || '', options: options }];
  box.innerHTML = drops.map(dropHtml).join('');
  bindDrops(box, drops, function (key, value) { renderBagGrid(value); });
}

function showBagDetail(item) {
  var box = el('bagDetail');
  if (!box || !item) return;
  var kind = bagKind(item);
  box.innerHTML =
    itemIconImg(item.template, 'bigic', true) +
    '<div class="dname r' + (item.rarity || 0) + '">' + esc(item.name || '(未命名)') + '</div>' +
    '<div class="hint">ID ' + item.template + ' · ' + esc(item.type_label || kind.label) +
      ' · 数量 ' + item.count + (item.worn ? ' · 已穿戴' : '') +
      (item.slot ? '<br>位置 ' + esc(item.slot) : '') + '</div>' +
    (item.worn
      ? '<div class="hint">已穿戴的物品不支持从这里删除。</div>'
      : '<button class="danger mini" id="bagDel">删除该物品</button>');
  var button = el('bagDel');
  if (button) button.onclick = function () {
    if (!confirm('删除 ' + item.name + ' ×' + item.count + '？')) return;
    el('bagMsg').textContent = '删除中…';
    api('/api/v3/bag-delete', {
      method: 'POST',
      body: { character: state.character.id, collection: item.collection || '', entry_key: item.slot }
    }).then(function () { loadCharacter(state.character.id); })
      .catch(function (error) { el('bagMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>'; });
  };
}

function loadVisuals() {
  api('/api/v3/character-visual?id=' + encodeURIComponent(state.character.id)).then(function (data) {
    var wear = data.wear || [];
    var avatars = data.avatars || [];
    var wearBox = el('wearSlots');
    var avatarBox = el('avatarSlots');
    if (wearBox) wearBox.innerHTML = wear.map(function (item) {
      return slotRow(item, item.slot_label || '');
    }).join('') || '<div class="empty">没有已穿戴的装备。</div>';
    if (avatarBox) avatarBox.innerHTML = avatars.map(function (item) {
      return slotRow(item, item.slot_label || '');
    }).join('') || '<div class="empty">没有已穿戴的时装。</div>';

    var wrap = el('portraitWrap');
    if (wrap) {
      wrap.innerHTML = '<img class="portrait" alt="外观" ' +
        'src="/api/v3/characters/' + encodeURIComponent(state.character.id) + '/portrait" ' +
        'onerror="this.closest(\'#portraitWrap\').innerHTML=\'<div class=empty>外观渲染失败：缺少对应的 NPK 资源（该职业暂未适配纸娃娃）。</div>\'">';
    }
    var info = el('portraitInfo');
    if (info) info.textContent = wear.length ? '装备 ' + wear.length + ' 件 · 时装 ' + avatars.length + ' 件' : '';
  }).catch(function (error) {
    var wearBox = el('wearSlots');
    var avatarBox = el('avatarSlots');
    if (wearBox) wearBox.innerHTML = '<span class="err">' + esc(error.message) + '</span>';
    if (avatarBox) avatarBox.innerHTML = '';
  });
}

// ---------- 发放页签（装备 / 物品 / 宠物 / 时装） ----------

function searchState(tab) {
  if (!state.search[tab]) {
    state.search[tab] = { q: '', type: '', typeScope: '', slot: '', levelMin: 0, levelMax: 0, rarity: '', job: '', chosen: [], page: 1 };
  }
  return state.search[tab];
}

function renderGrant() {
  var view = el('tabview');
  var preset = GRANT_TABS[state.tab];
  var search = searchState(state.tab);

  if (!state.chars.length) {
    view.innerHTML = '<div class="card"><div class="empty">请先在顶栏选择账号（发放目标从账号下的角色里选）。</div></div>';
    return;
  }

  var target = state.character ? state.character.id : (state.chars[0] ? state.chars[0].id : '');

  view.innerHTML =
    '<div class="grant-row">' +
      '<div class="grant-left">' +
        '<div class="card">' +
          '<h3 class="cardhead">物品搜索 <span class="tag">' + preset.hint + '</span>' +
            '<span class="cardtools"><button class="ghost mini" id="clearFilters">清除筛选</button></span>' +
          '</h3>' +
          '<div class="listtools">' +
            '<input id="q" class="qinput" placeholder="中文名 / 英文名 / ID" value="' + esc(search.q) + '">' +
            '<div class="fbar" id="fbar"></div>' +
          '</div>' +
          '<div id="res" class="reslist"></div>' +
          '<div class="pager" id="pager"></div>' +
          '<div class="hint" id="rescount"></div>' +
        '</div>' +
      '</div>' +
      '<div class="grant-right">' +
        '<div class="grant-sticky">' +
          ((state.tab === 'grant-avatar' || state.tab === 'grant-equip') ?
            '<div class="card try-card"><h3>试穿预览 <span class="tag">只在本工具里预览，不写库不发放</span></h3>' +
              '<div class="try-stage">' +
                '<div class="portraitwrap small" id="tryWrap"><div class="empty">在左侧搜索结果里点「试穿」查看上身效果。</div></div>' +
              '</div>' +
              '<div class="try-side" id="trySide">试穿会临时替换同部位的外观：再点其它物品可继续换，点「还原」恢复当前已穿戴外观。</div>' +
            '</div>' : '') +
          '<div class="card"><h3>待发放清单</h3>' +
            '<div class="enh-bulk" id="enhBulk">' +
              '<span class="enh-bulk-title">装备附加</span>' +
              '<select class="enh-select" id="bulkMode">' +
                '<option value="0">不强化</option>' +
                '<option value="1">强化</option>' +
                '<option value="2">增幅</option>' +
              '</select>' +
              '<select class="enh-select" id="bulkAmp" disabled>' + ampOptionsHtml(3) + '</select>' +
              '<select class="enh-select" id="bulkLevel">' + levelOptionsHtml(ENH_DEFAULT_LEVEL) + '</select>' +
              '<button class="ghost mini" id="bulkApply">应用到全部装备</button>' +
            '</div>' +
            // 锻造只对武器有意义：宠物/装扮页签里不可能有武器，整行不渲染。
            ((state.tab === 'grant-pet' || state.tab === 'grant-avatar') ? '' :
              '<div class="enh-bulk" id="forgeBulk">' +
                '<span class="enh-bulk-title">武器锻造</span>' +
                '<select class="enh-select" id="bulkForge">' + forgeOptionsHtml(0) + '</select>' +
                '<button class="ghost mini" id="forgeApply">应用到全部武器</button>' +
                '<span class="hint">锻造只对武器生效（+0 ~ +8）</span>' +
              '</div>') +
            '<div id="chosen"></div>' +
            '<div class="field gr-field"><label>目标角色</label><select id="gChar">' +
              state.chars.map(function (character) {
                return '<option value="' + esc(character.id) + '"' + (character.id === target ? ' selected' : '') + '>' +
                  esc(character.name) + ' (Lv.' + character.level + ')</option>';
              }).join('') + '</select></div>' +
            '<div class="field gr-field"><label>原因</label><input id="gReason" value="GM 工具发放"></div>' +
            '<div class="gr-actions"><button id="doGrant">执行发放</button><span class="hint" id="gMsg"></span></div>' +
            '<div class="hint">写入走本机服务端同一条 MySQL 路径；背包满或物品不存在会整笔报错。在线角色需重新选角后可见。</div>' +
          '</div>' +
        '</div>' +
      '</div>' +
    '</div>';

  // 筛选下拉跟在列表里：数据是异步来的，回来一批就重画一次工具条
  renderFilterBar(preset, search);
  loadTypes(function () { renderFilterBar(preset, search); });
  loadFilters(function () { renderFilterBar(preset, search); });
  if (preset.avatarSlots) loadJobs(function () { renderFilterBar(preset, search); });

  var timer = null;
  el('q').oninput = function () {
    search.q = this.value;
    clearTimeout(timer);
    timer = setTimeout(function () { doSearch(search, preset, true); }, 220);
  };
  el('clearFilters').onclick = function () {
    resetFilters(search);
    renderFilterBar(preset, search);
    doSearch(search, preset, true);
  };
  el('doGrant').onclick = function () { doGrant(search); };
  bindEnhanceBulk(search);
  doSearch(search, preset);
  renderChosen(search);
  if (state.tab === 'grant-avatar') renderTryPreview();
}

// ---------- 试穿预览 ----------

// 只有纸娃娃真正支持的类型才给「试穿」按钮：光环/皮肤/宠物等后端会忽略，别让用户点了没反应。
var TRY_ON_LABELS = [
  '[hat avatar]', '[hair avatar]', '[face avatar]', '[coat avatar]',
  '[pants avatar]', '[shoes avatar]', '[breast avatar]', '[waist avatar]',
  '[weapon avatar]', '[weapon]'
];
function canTryOn(item) {
  var label = ((item && item.type_label) || '').trim().toLowerCase();
  return TRY_ON_LABELS.indexOf(label) >= 0;
}

function tryOn(item) {
  if (!item || !item.id) return;
  var target = state.character ? state.character.id : (state.chars[0] ? state.chars[0].id : '');
  if (!target) { alert('请先在顶栏选择角色。'); return; }
  if (!state.tryItems) state.tryItems = [];
  // 同部位互斥：新试的顶替该部位已有那件（与纸娃娃渲染规则一致，清单里也只剩一件）。
  if (item.slot)
    state.tryItems = state.tryItems.filter(function (x) { return x.slot !== item.slot; });
  state.tryItems = state.tryItems.filter(function (x) { return x.id !== item.id; });
  state.tryItems.push({ id: item.id, name: item.name || ('ID ' + item.id), slot: item.slot || '' });
  renderTryPreview();
}

function removeTry(id) {
  if (!state.tryItems) return;
  state.tryItems = state.tryItems.filter(function (x) { return x.id !== id; });
  renderTryPreview();
}

// 试穿预览：支持多部位同时试穿（逐件临时替换同部位外观，不写库），
// 右侧是试穿清单网格——每行 图标 + 名称 + 部位 + 「还原」 + 「＋」(加入待发放清单)。
function renderTryPreview() {
  var wrap = el('tryWrap');
  if (!wrap) return;
  var search = searchState(state.tab);
  var target = state.character ? state.character.id : (state.chars[0] ? state.chars[0].id : '');
  var items = state.tryItems || (state.tryItems = []);
  if (!items.length || !target) {
    wrap.innerHTML = '<div class="empty">在左侧搜索结果里点「试穿」查看上身效果。</div>';
    el('trySide').innerHTML = '<div class="empty">试穿清单是空的。点「试穿」加入；多件会同时生效（同部位后点替换先点）。</div>';
    return;
  }
  var ids = items.map(function (x) { return x.id; }).join(',');
  wrap.innerHTML = '<div class="hint">渲染中…</div>';
  var img = new Image();
  var objectUrl = '';
  img.className = 'portrait';
  img.alt = '试穿预览';
  var releaseUrl = function () {
    if (objectUrl) { URL.revokeObjectURL(objectUrl); objectUrl = ''; }
  };
  img.onerror = function () {
    releaseUrl();
    wrap.innerHTML = '<div class="empty">试穿渲染失败：图片解码失败。</div>';
  };
  img.onload = function () {
    releaseUrl();
    wrap.innerHTML = '';
    wrap.appendChild(img);
    el('trySide').innerHTML = '<div class="hint">加载试穿清单…</div>';
    // 每件试穿物品取摘要（名称/部位/品级/图标），失败就用加入时的名字兜底。
    Promise.all(items.map(function (it) {
      return api('/api/v3/items/' + it.id).then(function (data) { return data; }).catch(function () { return null; });
    })).then(function (summaries) {
      var rows = items.map(function (it, index) {
        var s = summaries[index] || {};
        var name = s.name || it.name;
        var color = RARITY_COLORS[s.rarity] || '#e6e8ec';
        return '<div class="try-item">' +
          itemIconImg(it.id, 'try-ic', true) +
          '<span class="tinfo"><span style="color:' + color + '">' + esc(name) + '</span>' +
          '<span class="tag">' + esc(s.slot_label || s.type_label || ('ID ' + it.id)) + '</span></span>' +
          '<span class="tbtns">' +
            '<button class="ghost mini" data-trydel="' + it.id + '">还原</button>' +
            '<button class="ghost mini plus" data-tryadd="' + it.id + '" data-tryname="' + esc(name) +
              '" data-trytype="' + esc(s.type_label || '') + '" title="添加至待发放清单">＋</button>' +
          '</span></div>';
      }).join('');
      el('trySide').innerHTML =
        '<div class="try-head">试穿清单 <span class="tag">' + items.length + ' 件</span>' +
          '<button class="ghost mini" id="tryClearAll">全部还原</button></div>' +
        (rows || '<div class="empty">试穿清单是空的。</div>');
      el('tryClearAll').onclick = function () { state.tryItems = []; renderTryPreview(); };
      Array.prototype.forEach.call(el('trySide').querySelectorAll('button[data-trydel]'), function (button) {
        button.onclick = function () { removeTry(parseInt(button.dataset.trydel, 10)); };
      });
      Array.prototype.forEach.call(el('trySide').querySelectorAll('button[data-tryadd]'), function (button) {
        button.onclick = function () {
          addChosen(search, parseInt(button.dataset.tryadd, 10), button.dataset.tryname || '',
            button.dataset.trytype || '');
          button.textContent = '✓';
          setTimeout(function () { button.textContent = '＋'; }, 800);
        };
      });
    });
  };
  var url = '/api/v3/characters/' + encodeURIComponent(target) +
    '/portrait?try_item=' + encodeURIComponent(ids) + '&t=' + Date.now();
  fetch(url, { cache: 'no-store' }).then(function (response) {
    if (!response.ok) {
      return response.json().catch(function () { return null; }).then(function (payload) {
        throw new Error((payload && payload.error) || ('HTTP ' + response.status));
      });
    }
    return response.blob();
  }).then(function (blob) {
    if (!blob.type || blob.type.indexOf('image/') !== 0)
      throw new Error('服务端未返回图片');
    objectUrl = URL.createObjectURL(blob);
    img.src = objectUrl;
  }).catch(function (error) {
    releaseUrl();
    wrap.innerHTML = '<div class="empty">试穿渲染失败：' +
      esc(error && error.message ? error.message : String(error)) + '</div>';
  });
}

// ---------- 筛选：下拉勾选菜单（跟着列表走，不单独占一块） ----------

// 每一项的第一个选项是「全部」（value = 默认值）；勾其它项即单选覆盖，再点已勾选的项回到「全部」。
function dropHtml(drop) {
  var current = drop.options[0];
  drop.options.forEach(function (option) {
    if (String(option.value) === String(drop.value)) current = option;
  });
  var isDefault = String(current.value) === String(drop.options[0].value);
  var options = drop.options.map(function (option) {
    var checked = String(option.value) === String(current.value);
    var dot = option.color ? '<span class="dot" style="background:' + option.color + '"></span>' : '';
    var count = (option.count === '' || option.count === undefined || option.count === null)
      ? '' : '<span class="n">' + option.count + '</span>';
    return '<label class="fopt' + (checked ? ' checked' : '') + '">' +
      '<input type="checkbox" value="' + esc(option.value) + '"' + (checked ? ' checked' : '') + '>' +
      dot + '<span class="ftxt">' + esc(option.label) + '</span>' + count + '</label>';
  }).join('');
  return '<div class="fdrop" data-drop="' + esc(drop.key) + '">' +
    '<button type="button" class="fdrop-btn' + (isDefault ? '' : ' on') + '">' +
      '<span class="fdrop-name">' + esc(drop.label) + '</span>' +
      '<span class="fdrop-val">' + esc(current.label) + '</span>' +
      '<span class="fdrop-caret">▾</span>' +
    '</button>' +
    '<div class="fdrop-menu" hidden>' + options + '</div>' +
  '</div>';
}

function closeDropMenus() {
  Array.prototype.forEach.call(document.querySelectorAll('.fdrop-menu'), function (menu) {
    menu.hidden = true;
  });
}

function bindDrops(box, drops, onPick) {
  Array.prototype.forEach.call(box.querySelectorAll('.fdrop'), function (node) {
    var drop = null;
    drops.forEach(function (item) { if (item.key === node.dataset.drop) drop = item; });
    if (!drop) return;
    var button = node.querySelector('.fdrop-btn');
    var menu = node.querySelector('.fdrop-menu');
    button.onclick = function (event) {
      event.stopPropagation();
      var wasOpen = !menu.hidden;
      closeDropMenus();
      if (wasOpen) return;
      menu.hidden = false;
      // 默认左对齐；右边放不下就改成右对齐，避免菜单跑出窗口
      menu.style.left = '0';
      menu.style.right = 'auto';
      var rect = menu.getBoundingClientRect();
      if (rect.right > window.innerWidth - 8) {
        menu.style.left = 'auto';
        menu.style.right = '0';
      }
    };
    // 点菜单内部不要冒泡到 document，否则刚打开就被关掉
    menu.onclick = function (event) { event.stopPropagation(); };
    Array.prototype.forEach.call(menu.querySelectorAll('input[type=checkbox]'), function (input) {
      input.onchange = function () {
        var value = String(input.value) === String(drop.value)
          ? String(drop.options[0].value)
          : input.value;
        closeDropMenus();
        onPick(drop.key, value);
      };
    });
  });
}

function resetFilters(search) {
  search.type = ''; search.typeScope = ''; search.slot = '';
  search.levelMin = 0; search.levelMax = 0; search.rarity = ''; search.job = '';
}

function applyFilterPick(key, value, search) {
  if (key === 'typeScope') { search.typeScope = value; search.type = ''; }
  else if (key === 'type') search.type = value;
  else if (key === 'slot') search.slot = value;
  else if (key === 'job') search.job = value;
  else if (key === 'rarity') search.rarity = value;
  else if (key === 'level') {
    if (!value) { search.levelMin = 0; search.levelMax = 0; }
    else {
      var parts = String(value).split('-');
      search.levelMin = parseInt(parts[0], 10) || 0;
      search.levelMax = parseInt(parts[1], 10) || 0;
    }
  }
}

// 按当前页签组装筛选下拉；数据没到齐时先少给几个，数据回来会再画一次。
function buildFilterDrops(preset, search) {
  var drops = [];

  if (preset.typeChips) {
    // 宠物页：类型本身就是分组，直接给固定几类。
    drops.push({
      key: 'typeScope', label: '类型', value: search.typeScope || preset.types,
      options: preset.typeChips.map(function (chip) { return { value: chip.types, label: chip.label }; })
    });
  } else if (preset.typeFilter && state.types.length) {
    drops.push({
      key: 'type', label: '类型', value: search.type || '',
      options: [{ value: '', label: '全部类型' }].concat(state.types.map(function (type) {
        return { value: type.key, label: type.label, count: type.count };
      }))
    });
  }

  if (preset.slot && state.filters) {
    drops.push({
      key: 'slot', label: '部位', value: search.slot || '',
      options: [{ value: '', label: '全部部位', count: state.filters.equipment }]
        .concat(state.filters.slots.map(function (slot) {
          return { value: slot.key, label: slot.label, count: slot.count };
        }))
    });
  } else if (preset.avatarSlots) {
    drops.push({
      key: 'slot', label: '部位', value: search.slot || '',
      options: [{ value: '', label: '全部部位' }].concat(AVATAR_SLOTS.map(function (slot) {
        return { value: slot.key, label: slot.label };
      }))
    });
  }

  if (preset.avatarSlots && state.jobs && state.jobs.length) {
    drops.push({
      key: 'job', label: '职业', value: search.job || '',
      options: [{ value: '', label: '全部职业' }].concat(state.jobs.map(function (job) {
        return { value: job.key, label: job.label, count: job.count };
      }))
    });
  }

  if (preset.levelFilter !== false && state.filters) {
    var levelValue = (search.levelMin || search.levelMax) ? (search.levelMin + '-' + search.levelMax) : '';
    drops.push({
      key: 'level', label: '等级', value: levelValue,
      options: [{ value: '', label: '全部等级' }].concat(state.filters.levels.map(function (band) {
        return { value: band.min + '-' + band.max, label: band.label };
      }))
    });
  }

  if (state.filters) {
    drops.push({
      key: 'rarity', label: '品级', value: search.rarity || '',
      options: [{ value: '', label: '全部品级' }].concat(state.filters.rarities.map(function (rarity) {
        return { value: rarity.key, label: rarity.label, color: RARITY_COLORS[parseInt(rarity.key, 10)] };
      }))
    });
  }

  return drops;
}

function renderFilterBar(preset, search) {
  var bar = el('fbar');
  if (!bar) return;
  var drops = buildFilterDrops(preset, search);
  bar.innerHTML = drops.map(dropHtml).join('');
  bindDrops(bar, drops, function (key, value) {
    applyFilterPick(key, value, search);
    renderFilterBar(preset, search);
    doSearch(search, preset, true);
  });
}

function loadTypes(done) {
  if (state.types.length) { done(); return; }
  api('/api/v3/types').then(function (data) {
    state.types = data.types || [];
    done();
  }).catch(function (error) {
    var box = el('rescount');
    if (box) box.innerHTML = '<span class="err">' + esc(error.message) + '</span>';
  });
}

function loadFilters(done) {
  if (state.filters) { done(); return; }
  api('/api/v3/filters').then(function (data) {
    state.filters = data;
    done();
  }).catch(function (error) {
    var box = el('rescount');
    if (box) box.innerHTML = '<span class="err">' + esc(error.message) + '</span>';
  });
}

// 装扮部位筛选：常规 8 部位 + 皮肤 / 光环 / 武器装扮（键 = [equipment type] 去括号）。
var AVATAR_SLOTS = [
  { key: 'hat avatar',    label: '帽子' },
  { key: 'hair avatar',   label: '头发' },
  { key: 'face avatar',   label: '脸部' },
  { key: 'breast avatar', label: '胸部' },
  { key: 'coat avatar',   label: '上衣' },
  { key: 'pants avatar',  label: '下装' },
  { key: 'shoes avatar',  label: '鞋' },
  { key: 'waist avatar',  label: '腰带' },
  { key: 'skin avatar',   label: '皮肤' },
  { key: 'aurora avatar', label: '光环' },
  { key: 'weapon avatar', label: '武器装扮' },
];

function loadJobs(done) {
  if (state.jobs) { done(); return; }
  api('/api/v3/jobs').then(function (data) {
    state.jobs = data.jobs || [];
    done();
  }).catch(function () {
    state.jobs = [];
    done();
  });
}

var GRANT_PAGE_SIZE = 20;
// 搜索请求序号：翻页 / 改筛选时丢弃过期响应，避免慢响应把列表覆盖回上一页
var searchSeq = 0;

function doSearch(search, preset, resetPage) {
  var box = el('res');
  if (!box) return;
  if (resetPage) search.page = 1;
  var page = Math.max(1, search.page || 1);
  var seq = ++searchSeq;
  // 类型组 chip（如宠物页的五类）优先于页签默认范围；其它页签仍是 preset.types。
  var typesParam = search.typeScope ? search.typeScope : (preset.types || '');
  var url = '/api/v3/items?q=' + encodeURIComponent(search.q || '') +
    '&types=' + encodeURIComponent(typesParam) +
    '&type=' + encodeURIComponent(search.type || '') +
    '&slot=' + encodeURIComponent(search.slot || '') +
    '&level_min=' + (search.levelMin || '') +
    '&level_max=' + (search.levelMax || '') +
    '&rarity=' + encodeURIComponent(search.rarity || '') +
    '&job=' + encodeURIComponent(search.job || '') +
    '&limit=' + GRANT_PAGE_SIZE + '&offset=' + ((page - 1) * GRANT_PAGE_SIZE);
  // 只把列表区压暗，不动布局，翻页时就地换内容
  box.classList.add('busy');
  api(url).then(function (data) {
    if (seq !== searchSeq) return;              // 已发起更新的请求，丢弃这次结果
    box.classList.remove('busy');
    var total = data.total || 0;
    var pages = Math.max(1, Math.ceil(total / GRANT_PAGE_SIZE));
    if (page > pages) { page = pages; search.page = pages; }
    el('rescount').textContent = '命中 ' + total + ' 条 · 每页 ' + GRANT_PAGE_SIZE + ' 条';
    box.innerHTML = (data.items || []).map(function (item) {
      var color = RARITY_COLORS[item.rarity] || '#e6e8ec';
      var parts = ['ID ' + item.id];
      if (item.level) parts.push('Lv' + item.level);
      if (item.rarity_label) parts.push(item.rarity_label);
      if (item.grade) parts.push('品级值 ' + item.grade);
      // 试穿按「部位」去重：同部位再试会顶替清单里的上一件。
      var trySlot = item.type_label === '[weapon]' ? '武器' : (item.slot_label || item.type_label || '');
      var tryBtn = canTryOn(item)
        ? '<button class="ghost mini" data-try="' + item.id + '" data-try-name="' + esc(item.name || '') +
          '" data-try-slot="' + esc(trySlot) + '">试穿</button>'
        : '';
      return '<div class="row2" data-id="' + item.id + '">' +
        '<span style="display:flex;align-items:center;gap:8px">' +
          itemIconImg(item.id, 'ic', true) +
          '<span><span style="color:' + color + '">' + esc(item.name || '(未命名)') + '</span> ' +
          '<span class="tag">' + esc(parts.join(' · ')) + '</span></span></span>' +
        '<span style="display:flex;align-items:center;gap:8px">' +
          '<span class="tag">' + esc(item.slot_label || item.type_label || '') + '</span>' + tryBtn +
          '<button class="ghost mini plus" data-add="' + item.id + '" data-add-name="' + esc(item.name || '') +
          '" data-add-type="' + esc(item.type_label || '') +
          '" title="添加至待发放清单">＋</button></span></div>';
    }).join('') || '<div class="row2 empty">没有匹配的物品（换关键词或清除筛选）</div>';

    // 翻页条：只换列表内容，不刷新整页、不滚动窗口
    var pager = el('pager');
    if (pager) {
      pager.innerHTML =
        '<button class="ghost mini" id="pgPrev"' + (page <= 1 ? ' disabled' : '') + '>上一页</button>' +
        '<span class="pginfo">第 ' + page + ' / ' + pages + ' 页</span>' +
        '<button class="ghost mini" id="pgNext"' + (page >= pages ? ' disabled' : '') + '>下一页</button>';
      el('pgPrev').onclick = function () {
        if (search.page <= 1) return;
        search.page--;
        doSearch(search, preset);
      };
      el('pgNext').onclick = function () {
        if (search.page >= pages) return;
        search.page++;
        doSearch(search, preset);
      };
    }
    box.scrollTop = 0;

    // 行尾「＋」= 加入待发放清单（行本身不再响应点击）。
    Array.prototype.forEach.call(box.querySelectorAll('button[data-add]'), function (button) {
      button.onclick = function (event) {
        event.stopPropagation();
        addChosen(search, parseInt(button.dataset.add, 10), button.dataset.addName || '',
          button.dataset.addType || '');
        button.textContent = '✓';
        setTimeout(function () { button.textContent = '＋'; }, 800);
      };
    });
    Array.prototype.forEach.call(box.querySelectorAll('button[data-try]'), function (button) {
      button.onclick = function (event) {
        event.stopPropagation();
        tryOn({ id: parseInt(button.dataset.try, 10), name: button.dataset.tryName, slot: button.dataset.trySlot });
      };
    });
  }).catch(function (error) {
    if (seq !== searchSeq) return;
    box.classList.remove('busy');
    el('rescount').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
  });
}

// ---------- 装备强化 / 增幅 ----------

// 该物品能否写强化位（部位白名单，不含时装/宠物/宠物装备/称号）。
function isEnhanceable(item) {
  var label = String((item && item.typeLabel) || '').trim().toLowerCase();
  return ENHANCE_TYPES.indexOf(label) >= 0;
}

// 锻造只对武器开放（后端同样硬拦，其它部位传非 0 会整笔报错）。
function isForgeable(item) {
  var label = String((item && item.typeLabel) || '').trim().toLowerCase();
  return label === '[weapon]';
}

function ampName(code) {
  for (var i = 0; i < AMPLIFY_TYPES.length; i++) {
    if (AMPLIFY_TYPES[i][0] === Number(code)) return AMPLIFY_TYPES[i][1];
  }
  return '';
}

function ampOptionsHtml(selected) {
  return AMPLIFY_TYPES.map(function (pair) {
    return '<option value="' + pair[0] + '"' + (pair[0] === Number(selected) ? ' selected' : '') + '>' +
      pair[1] + '</option>';
  }).join('');
}

function levelOptionsHtml(selected) {
  var html = '';
  for (var level = 0; level <= ENH_MAX_LEVEL; level++) {
    html += '<option value="' + level + '"' + (level === Number(selected) ? ' selected' : '') + '>+' + level + '</option>';
  }
  return html;
}

function forgeOptionsHtml(selected) {
  var html = '<option value="0"' + (Number(selected) === 0 ? ' selected' : '') + '>不锻造</option>';
  for (var level = 1; level <= FORGE_MAX_LEVEL; level++) {
    html += '<option value="' + level + '"' + (level === Number(selected) ? ' selected' : '') + '>锻造 +' + level + '</option>';
  }
  return html;
}

function enhSummary(item) {
  var parts = [];
  if (item.upgrade) parts.push('+' + item.upgrade + (item.amplify ? ' 增幅·' + ampName(item.amplify) : ' 强化'));
  if (item.forge) parts.push('锻造 +' + item.forge);
  return parts.join(' · ');
}

function addChosen(search, id, name, typeLabel) {
  for (var index = 0; index < search.chosen.length; index++) {
    if (search.chosen[index].id === id) {
      search.chosen[index].amount++;
      renderChosen(search);
      return;
    }
  }
  search.chosen.push({ id: id, name: name, amount: 1, typeLabel: typeLabel || '', upgrade: 0, amplify: 0, forge: 0 });
  renderChosen(search);
}

function renderChosen(search) {
  var box = el('chosen');
  if (!box) return;
  box.innerHTML = search.chosen.map(function (item, index) {
    var enhanceable = isEnhanceable(item);
    var forgeable = isForgeable(item);
    var mode = item.amplify ? 2 : (item.upgrade ? 1 : 0);
    var ampValue = item.amplify || 3;
    var summary = enhSummary(item);
    var enhRow = '';
    if (enhanceable) {
      enhRow +=
        '<select class="enh-select" data-mode="' + index + '" title="强化 / 增幅">' +
          '<option value="0"' + (mode === 0 ? ' selected' : '') + '>不强化</option>' +
          '<option value="1"' + (mode === 1 ? ' selected' : '') + '>强化</option>' +
          '<option value="2"' + (mode === 2 ? ' selected' : '') + '>增幅</option>' +
        '</select>' +
        '<select class="enh-select" data-amp="' + index + '" title="增幅属性"' +
          (mode === 2 ? '' : ' disabled') + '>' + ampOptionsHtml(ampValue) + '</select>' +
        '<select class="enh-select" data-lv="' + index + '" title="强化 / 增幅等级"' +
          (mode === 0 ? ' disabled' : '') + '>' + levelOptionsHtml(item.upgrade) + '</select>';
    }
    if (forgeable) {
      enhRow +=
        '<span class="enh-forge">' +
          '<span class="enh-forge-lb">锻造</span>' +
          '<select class="enh-select" data-forge="' + index + '" title="锻造等级（只对武器生效，0-8）">' +
            forgeOptionsHtml(item.forge) + '</select>' +
        '</span>';
    }
    return '<div class="chosen' + (enhRow ? ' has-enh' : '') + '">' +
      '<div class="chosen-line">' +
        itemIconImg(item.id, 'ic', true) +
        '<span class="chosen-name">' + esc(item.name) + '</span>' +
        '<span class="tag">ID ' + item.id + '</span>' +
        '<input type="number" min="1" value="' + item.amount + '" data-i="' + index + '">' +
        '<button class="ghost mini" data-del="' + index + '">移除</button>' +
      '</div>' +
      (enhRow
        ? '<div class="chosen-enh">' + enhRow +
            '<span class="enh-sum">' + esc(summary) + '</span>' +
          '</div>'
        : '') +
    '</div>';
  }).join('') || '<div class="empty">点左侧搜索结果物品后方的「＋」加入清单。</div>';

  Array.prototype.forEach.call(box.querySelectorAll('input[data-i]'), function (input) {
    input.onchange = function () {
      search.chosen[parseInt(input.dataset.i, 10)].amount = Math.max(1, parseInt(input.value, 10) || 1);
    };
  });
  Array.prototype.forEach.call(box.querySelectorAll('button[data-del]'), function (button) {
    button.onclick = function () {
      search.chosen.splice(parseInt(button.dataset.del, 10), 1);
      renderChosen(search);
    };
  });
  Array.prototype.forEach.call(box.querySelectorAll('select[data-mode]'), function (select) {
    select.onchange = function () {
      var item = search.chosen[parseInt(select.dataset.mode, 10)];
      var mode = num(select.value);
      if (mode === 0) {
        item.upgrade = 0;
        item.amplify = 0;
      } else {
        if (!item.upgrade) item.upgrade = ENH_DEFAULT_LEVEL;
        item.amplify = mode === 2 ? (item.amplify || 3) : 0;
      }
      renderChosen(search);
    };
  });
  Array.prototype.forEach.call(box.querySelectorAll('select[data-amp]'), function (select) {
    select.onchange = function () {
      var item = search.chosen[parseInt(select.dataset.amp, 10)];
      item.amplify = num(select.value) || 3;
      renderChosen(search);
    };
  });
  Array.prototype.forEach.call(box.querySelectorAll('select[data-lv]'), function (select) {
    select.onchange = function () {
      var item = search.chosen[parseInt(select.dataset.lv, 10)];
      item.upgrade = Math.max(0, Math.min(ENH_MAX_LEVEL, num(select.value)));
      if (item.upgrade === 0) item.amplify = 0;
      renderChosen(search);
    };
  });
  Array.prototype.forEach.call(box.querySelectorAll('select[data-forge]'), function (select) {
    select.onchange = function () {
      var item = search.chosen[parseInt(select.dataset.forge, 10)];
      item.forge = Math.max(0, Math.min(FORGE_MAX_LEVEL, num(select.value)));
      renderChosen(search);
    };
  });
}

// 批量设置：一次把模式/属性/等级套用到清单里所有可强化装备。
function bindEnhanceBulk(search) {
  var modeSel = el('bulkMode');
  if (!modeSel) return;
  var ampSel = el('bulkAmp');
  var lvSel = el('bulkLevel');
  ampSel.disabled = num(modeSel.value) !== 2;
  lvSel.disabled = num(modeSel.value) === 0;
  modeSel.onchange = function () {
    var mode = num(modeSel.value);
    ampSel.disabled = mode !== 2;
    lvSel.disabled = mode === 0;
  };
  el('bulkApply').onclick = function () {
    var mode = num(modeSel.value);
    var amplify = num(ampSel.value) || 3;
    var level = Math.max(0, Math.min(ENH_MAX_LEVEL, num(lvSel.value)));
    var touched = 0;
    search.chosen.forEach(function (item) {
      if (!isEnhanceable(item)) return;
      touched++;
      if (mode === 0) { item.upgrade = 0; item.amplify = 0; }
      else if (mode === 1) { item.upgrade = level; item.amplify = 0; }
      else { item.upgrade = level; item.amplify = amplify; }
    });
    renderChosen(search);
    var message = el('gMsg');
    if (message) {
      message.innerHTML = touched
        ? '<span class="ok">已把 ' + (mode === 0 ? '不强化' : '+' + level + (mode === 2 ? ' 增幅·' + ampName(amplify) : ' 强化')) +
          ' 套用到 ' + touched + ' 件装备</span>'
        : '<span class="err">清单里还没有可强化 / 增幅的装备</span>';
    }
  };

  // 批量锻造：只落在武器上，其它部位跳过（后端同样只认武器）。
  var forgeSel = el('bulkForge');
  var forgeButton = el('forgeApply');
  if (!forgeSel || !forgeButton) return;
  forgeButton.onclick = function () {
    var forge = Math.max(0, Math.min(FORGE_MAX_LEVEL, num(forgeSel.value)));
    var weapons = 0;
    search.chosen.forEach(function (item) {
      if (!isForgeable(item)) return;
      weapons++;
      item.forge = forge;
    });
    renderChosen(search);
    var note = el('gMsg');
    if (note) {
      note.innerHTML = weapons
        ? '<span class="ok">已把 ' + (forge === 0 ? '不锻造' : '锻造 +' + forge) + ' 套用到 ' + weapons + ' 件武器</span>'
        : '<span class="err">清单里还没有武器（锻造只对武器生效）</span>';
    }
  };
}

function doGrant(search) {
  var target = el('gChar').value;
  var message = el('gMsg');
  if (!target) { message.innerHTML = '<span class="err">请先选择目标角色。</span>'; return; }
  if (!search.chosen.length) { message.innerHTML = '<span class="err">待发放清单是空的，先点搜索结果后方的「＋」加入。</span>'; return; }

  el('doGrant').disabled = true;
  message.textContent = '提交中…';
  api('/api/v3/grant', {
    method: 'POST',
    body: {
      account: state.account,
      character: target,
      reason: el('gReason').value || 'GM 工具发放',
      items: search.chosen.map(function (item) {
        return {
          template: item.id,
          amount: item.amount,
          upgrade: item.upgrade || 0,
          amplify: item.amplify || 0,
          forge: item.forge || 0
        };
      })
    }
  }).then(function (data) {
    message.innerHTML = '<span class="ok">' + esc(data.message) + '</span> ' + esc(data.note || '');
    search.chosen = [];
    renderChosen(search);
    if (state.character) loadCharacter(state.character.id);
  }).catch(function (error) {
    message.innerHTML = '<span class="err">' + esc(error.message) + '</span>';
  }).then(function () { el('doGrant').disabled = false; });
}

// ---------- 操作记录 ----------

function renderHistory() {
  var view = el('tabview');
  if (!state.account) {
    view.innerHTML = '<div class="card"><div class="empty">请先在顶栏选择账号。</div></div>';
    return;
  }
  view.innerHTML = '<div class="card"><h3>操作记录 <span class="tag">最近 100 条 · 按账号过滤</span></h3>' +
    '<div id="hist" class="hint">载入中…</div></div>';
  api('/api/v3/history?account=' + encodeURIComponent(state.account)).then(function (data) {
    var rows = (data.history || []).map(function (row) {
      var detail = [];
      if (row.gold) detail.push('金币 ' + (row.gold > 0 ? '+' : '') + row.gold);
      if (row.cera) detail.push('点券 ' + (row.cera > 0 ? '+' : '') + row.cera);
      if (row.level) detail.push('等级 → ' + row.level);
      (row.items || []).forEach(function (item) {
        var enh = item.upgrade
          ? ' ' + (item.amplify ? '+' + item.upgrade + ' 增幅·' + ampName(item.amplify) : '+' + item.upgrade + ' 强化')
          : '';
        if (item.forge) enh += ' 锻造 +' + item.forge;
        detail.push('ID ' + item.template + ' × ' + item.amount + enh);
      });
      return '<div>' + esc(row.at) + ' · ' + esc(row.reason) +
        (detail.length ? ' · ' + esc(detail.join('，')) : '') + '</div>';
    }).join('');
    el('hist').innerHTML = rows || '还没有操作记录。';
  }).catch(function (error) {
    el('hist').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
  });
}

// ---------- 设置 ----------

var settingsPoll = null;
var serverFormFilled = false;

function stopSettingsPoll() {
  if (settingsPoll) { clearTimeout(settingsPoll); settingsPoll = null; }
}

function renderSettings() {
  var view = el('tabview');
  view.innerHTML =
    '<div class="card"><h3>客户端资源（NPK）</h3>' +
      '<div class="desc">物品图标与角色外观都从客户端 NPK 资源解码。这里配置 ImagePacks2 所在文件夹，' +
      '保存后立即重新加载并写回 config.ini（重启后依然生效）。</div>' +
      '<div class="setgrid"><label>NPK 文件夹</label>' +
        '<div class="setrow"><input id="npkPath" placeholder="例：G:/…/90CN-S5A3/ImagePacks2">' +
        '<button class="ghost" id="npkPick">浏览…</button>' +
        '<button id="npkSave">保存并重新加载</button></div></div>' +
      '<div class="hint" id="npkMsg"></div>' +
      '<div class="hint" id="npkStatus"></div>' +
    '</div>' +

    '<div class="card"><h3>物品索引（PVF）</h3>' +
      '<div class="desc">物品名称、品级、部位都读自 Script.pvf。这里可以直接指定<b>本地 PVF 文件</b>，' +
      '不再依赖服务端目录 —— 以后服务端搬到云上时，本地留一份同版本的 Script.pvf 就能建索引。</div>' +
      '<div class="setgrid"><label>Script.pvf</label>' +
        '<div class="setrow"><input id="pvfPath" placeholder="例：G:/…/Server/runtime/data/dnf/Script.pvf">' +
        '<button class="ghost" id="pvfPick">浏览…</button>' +
        '<button id="pvfSave">保存并加载</button></div></div>' +
      '<div class="hint" id="pvfMsg"></div>' +
      '<div class="hint" id="pvfStatus"></div>' +
      '<div class="btnrow" style="margin-top:10px"><button class="ghost" id="pvfBuild">构建物品索引</button></div>' +
    '</div>' +

    '<div class="card"><h3>服务端连接（MySQL）</h3>' +
      '<div class="desc">不填任何东西时：自动连本机服务端的 MySQL（从 Server/runtime/config/instance.json 读，无需操作）。' +
      '<b>要连云服务器，下面五项全部手动填写</b>：' +
      '主机 = 云服务器公网 IP 或域名；端口 = 那台机器 MySQL 的端口；' +
      '<b>数据库 = 服务端的库名，手动填，必须和云服务器上 instance.json 里 database.name 一致（默认 dnf_local）</b>；' +
      '账号 / 密码 = 那台 MySQL 的账号。填完先「测试连接」，通过了再「保存并应用」。</div>' +
      '<div class="setgrid">' +
        '<label>主机</label><input id="srvHost" placeholder="云服务器公网 IP 或域名，本机就填 127.0.0.1">' +
        '<label>端口</label><input id="srvPort" placeholder="MySQL 端口，本机 / 云服务器默认 3306">' +
        '<label>数据库</label><input id="srvDb" placeholder="库名，手动填，默认 dnf_local">' +
        '<label>账号</label><input id="srvUser" placeholder="MySQL 账号，通常是 root">' +
        '<label>密码</label><input id="srvPwd" type="password" placeholder="MySQL 密码">' +
      '</div>' +
      '<div class="btnrow" style="margin-top:12px">' +
        '<button class="ghost" id="srvTest">测试连接</button>' +
        '<button id="srvSave">保存并应用</button>' +
        '<button class="ghost" id="srvSaveOnly">仅保存</button>' +
        '<button class="ghost" id="srvReset">恢复自动探测</button>' +
      '</div>' +
      '<div class="hint" id="srvMsg"></div>' +
      '<div class="hint" id="srvStatus"></div>' +
      '<div class="hint">连云服务器的完整步骤：① 在云服务器上启动服务端（MySQL 监听 0.0.0.0）；' +
        '② 安全组 / 防火墙放通 MySQL 端口；③ MySQL 账号允许从你的 IP 登录' +
        '（如 <span class="tag">\'root\'@\'%\'</span>）；④ 上面填好后先「测试连接」，再「保存并应用」。</div>' +
    '</div>' +

    '<div class="card"><h3>其它</h3>' +
      '<div class="desc">等级上限在 config.ini 的 level_cap（当前按 90 级版本，写入超过 90 会被拒绝）；' +
      '配置文件路径见下方。</div>' +
      '<div class="hint" id="cfgPath"></div>' +
    '</div>';

  serverFormFilled = false;

  api('/api/v3/settings').then(applySettings).catch(function (error) {
    el('npkStatus').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
  });

  // NPK
  el('npkPick').onclick = function () {
    pickPath('npk', el('npkPath').value.trim(), function (path) { el('npkPath').value = path; });
  };
  el('npkSave').onclick = function () {
    var path = el('npkPath').value.trim();
    if (!path) { el('npkMsg').innerHTML = '<span class="err">请先填写路径。</span>'; return; }
    el('npkMsg').textContent = '保存并加载中…';
    api('/api/v3/settings/npk', { method: 'POST', body: { path: path } }).then(function (data) {
      el('npkMsg').innerHTML = '<span class="ok">' + esc(data.message || '已保存。') + '</span>';
      el('npkPath').value = data.npk_path || path;
      renderNpkStatus(data);
    }).catch(function (error) {
      el('npkMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
    });
  };

  // PVF
  el('pvfPick').onclick = function () {
    pickPath('pvf', el('pvfPath').value.trim(), function (path) { el('pvfPath').value = path; });
  };
  el('pvfSave').onclick = function () {
    var path = el('pvfPath').value.trim();
    if (!path) { el('pvfMsg').innerHTML = '<span class="err">请先选择 Script.pvf。</span>'; return; }
    el('pvfMsg').textContent = '正在读取 PVF（大文件约几秒）…';
    api('/api/v3/settings/pvf', { method: 'POST', body: { path: path } }).then(function (data) {
      el('pvfMsg').innerHTML = (data.pvf_ready ? '<span class="ok">' : '<span class="err">') +
        esc(data.message || '已保存。') + '</span>';
      applySettings(data);
    }).catch(function (error) {
      el('pvfMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
    });
  };
  el('pvfBuild').onclick = function () {
    el('pvfMsg').textContent = '正在检查本地缓存并启动索引…';
    api('/api/pvf/build-name-index', { method: 'POST' }).then(function (data) {
      el('pvfMsg').innerHTML = '<span class="ok">' + esc(data.note || '已开始。') + '</span>';
      renderPvfStatus(data.status || {});
      pollPvf();
    }).catch(function (error) {
      el('pvfMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
    });
  };

  // 服务端连接
  el('srvTest').onclick = function () {
    var body = readServerForm();
    el('srvMsg').textContent = '连接中…';
    api('/api/v3/settings/server/test', { method: 'POST', body: body }).then(function (data) {
      el('srvMsg').innerHTML = '<span class="ok">' + esc(data.message || '连接成功。') + '</span>';
    }).catch(function (error) {
      el('srvMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
    });
  };
  el('srvSave').onclick = function () { saveServer(true); };
  el('srvSaveOnly').onclick = function () { saveServer(false); };
  el('srvReset').onclick = function () {
    el('srvMsg').textContent = '恢复中…';
    api('/api/v3/settings/server/reset', { method: 'POST' }).then(function (data) {
      el('srvMsg').innerHTML = '<span class="ok">' + esc(data.message) + '</span>';
      serverFormFilled = false;
      applySettings({ server: data.server });
      reloadAfterServerChange();
    }).catch(function (error) {
      el('srvMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
    });
  };
}

function pickPath(kind, hint, apply) {
  var query = '/api/v3/settings/pick?kind=' + encodeURIComponent(kind) +
    '&hint=' + encodeURIComponent(hint || '');
  api(query).then(function (data) {
    if (data.path) apply(data.path);
  }).catch(function (error) {
    // 「已取消选择」不用弹红字
    if (error.message && error.message.indexOf('已取消') >= 0) return;
    var box = el(kind === 'pvf' ? 'pvfMsg' : 'npkMsg');
    if (box) box.innerHTML = '<span class="err">' + esc(error.message) + '</span>';
  });
}

function applySettings(data) {
  if (data.npk_path !== undefined && el('npkPath')) el('npkPath').value = data.npk_path || '';
  if (data.pvf_path !== undefined && el('pvfPath')) el('pvfPath').value = data.pvf_path || '';
  if (data.config_path && el('cfgPath')) el('cfgPath').textContent = '配置文件：' + data.config_path;
  renderNpkStatus(data);
  renderPvfStatus(data);
  if (data.server) renderServerStatus(data.server);
  if (data.server && !serverFormFilled) {
    fillServerForm(data.server);
    serverFormFilled = true;
  }
}

function fillServerForm(server) {
  if (!el('srvHost')) return;
  el('srvHost').value = server.host || '';
  el('srvPort').value = server.port || 3306;
  el('srvDb').value = server.database || '';
  el('srvUser').value = server.user || '';
  el('srvPwd').value = server.password || '';
}

function readServerForm() {
  return {
    host: el('srvHost').value.trim(),
    port: num(el('srvPort').value) || 3306,
    database: el('srvDb').value.trim(),
    user: el('srvUser').value.trim(),
    password: el('srvPwd').value
  };
}

function saveServer(shouldTest) {
  var body = readServerForm();
  body.test = shouldTest;
  el('srvMsg').textContent = shouldTest ? '测试并保存中…' : '保存中…';
  api('/api/v3/settings/server', { method: 'POST', body: body }).then(function (data) {
    el('srvMsg').innerHTML = (data.applied ? '<span class="ok">' : '<span class="err">') +
      esc(data.message || '已保存。') + '</span>';
    renderServerStatus(data.server || {});
    reloadAfterServerChange();
  }).catch(function (error) {
    el('srvMsg').innerHTML = '<span class="err">' + esc(error.message) + '</span>';
  });
}

function reloadAfterServerChange() {
  state.account = '';
  state.accountName = '';
  state.character = null;
  state.chars = [];
  writeStored(LS_CHARACTER, '');
  renderCharbar();
  loadOverview().then(function () {
    if (state.account) loadCharacters();
  }).catch(function () { });
}

function renderServerStatus(server) {
  var box = el('srvStatus');
  if (!box) return;
  var target = (server.host || '?') + ':' + (server.port || 0) + '/' + (server.database || '?');
  box.innerHTML = '当前生效：<b>' + esc(target) + '</b> · 账号 ' + esc(server.user || '?') +
    (server.custom_connection
      ? ' · <span class="ok">使用自定义连接（config.ini 的 mysql_connection）</span>'
      : ' · 自动探测本机服务端');
}

function pollPvf() {
  stopSettingsPoll();
  settingsPoll = setTimeout(function () {
    if (state.tab !== 'settings') return;
    api('/api/v3/settings').then(function (data) {
      renderPvfStatus(data);
      if (data.pvf_name_building) pollPvf();
      else if (data.pvf_name_ready && el('pvfMsg'))
        el('pvfMsg').innerHTML = '<span class="ok">物品索引已就绪：' + num(data.pvf_name_count) + ' 件。</span>';
    }).catch(function () { });
  }, 2000);
}

function renderNpkStatus(data) {
  var box = el('npkStatus');
  if (!box) return;
  if (data.npk_ready === undefined) return;
  box.innerHTML = data.npk_ready
    ? '<span class="ok">NPK 已加载（按需解码图标 / 外观）。</span>'
    : '<span class="err">NPK 未加载' + (data.npk_error ? '：' + esc(data.npk_error) : '。') + '</span>';
}

function renderPvfStatus(data) {
  var box = el('pvfStatus');
  if (!box) return;
  if (data.pvf_ready === undefined && data.ready === undefined) return;

  var ready = data.pvf_ready !== undefined ? data.pvf_ready : data.ready;
  var error = data.pvf_error !== undefined ? data.pvf_error : data.error;
  var nameReady = data.pvf_name_ready !== undefined ? data.pvf_name_ready : data.name_index_ready;
  var building = data.pvf_name_building !== undefined ? data.pvf_name_building : data.name_index_building;
  var done = data.pvf_name_done !== undefined ? data.pvf_name_done : data.name_index_done;
  var total = data.pvf_name_total !== undefined ? data.pvf_name_total : data.name_index_total;
  var count = data.pvf_name_count !== undefined ? data.pvf_name_count : data.name_index_count;

  var lines = [];
  if (ready) {
    lines.push('<span class="ok">PVF 已加载</span> · 文件 ' + num(data.pvf_files) +
      ' · 装备 ' + num(data.pvf_equipment) + ' / 堆叠 ' + num(data.pvf_stackable));
    if (nameReady)
      lines.push('名称索引：<span class="ok">已就绪 ' + num(count) + ' 件</span>');
    else if (building)
      lines.push('名称索引：构建中 ' + num(done) + ' / ' + num(total));
    else
      lines.push('名称索引：<span class="err">未建立（搜索会退化成遍历 PVF，很慢）</span>');
  } else {
    lines.push('<span class="err">PVF 未加载：' + esc(error || '未设置路径') + '</span>');
  }
  box.innerHTML = lines.join('<br>');
}

// ---------- 启动 ----------

el('account').onchange = function () {
  state.account = this.value;
  var found = state.accounts.filter(function (account) { return account.id === state.account; })[0];
  state.accountName = found ? found.username : '';
  state.character = null;
  state.chars = [];
  writeStored(LS_ACCOUNT, state.account);
  writeStored(LS_CHARACTER, '');   // 换账号后角色选择作废
  renderCharbar();
  renderView();
  loadCharacters();
};
el('character').onchange = function () { loadCharacter(this.value); };
el('reconnect').onclick = function () {
  el('charbar').textContent = '重新连接中…';
  loadOverview().then(function () {
    if (state.account) loadCharacters();
  }).catch(function () { /* 错误已在条里显示 */ });
};
el('refresh').onclick = function () {
  loadOverview().then(function () {
    if (state.account) {
      loadCharacters();
      if (state.character) loadCharacter(state.character.id);
    }
  }).catch(function () { });
};

// ---------- 无边框窗口（只在桌面版壳里生效，浏览器里打开保持原样） ----------

(function initWindowChrome() {
  var wv = window.chrome && window.chrome.webview;

  if (!wv || typeof wv.postMessage !== 'function') {
    el('winctl').style.display = 'none';
    return;
  }

  document.body.classList.add('frameless');

  function send(msg) {
    try { wv.postMessage(msg); } catch (e) { /* 壳没起来就当没点 */ }
  }

  // 顶栏里这些控件自己吃鼠标，不能当拖动区
  var INTERACTIVE = 'select,input,textarea,button,a,label,.pick,.winctl';

  function isInteractive(ev) {
    return !!(ev.target && ev.target.closest && ev.target.closest(INTERACTIVE));
  }

  var bar = document.querySelector('.topbar');
  var maxBtn = el('wc-max');
  var maximized = false;

  function setMaxIcon(on) {
    maximized = on;
    maxBtn.textContent = on ? '❐' : '▢';
    maxBtn.title = on ? '还原' : '最大化';
  }

  function toggleMax() {
    setMaxIcon(!maximized);
    send('max');
  }

  // 拖动：按住顶栏空白处移动窗口（双击 = 最大化/还原）
  bar.addEventListener('mousedown', function (ev) {
    if (ev.button !== 0 || ev.detail > 1) return;
    if (isInteractive(ev)) return;
    ev.preventDefault();
    send('drag');
  });

  bar.addEventListener('dblclick', function (ev) {
    if (isInteractive(ev)) return;
    ev.preventDefault();
    toggleMax();
  });

  el('wc-min').onclick = function () { send('min'); };
  maxBtn.onclick = toggleMax;
  el('wc-close').onclick = function () { send('close'); };

  // 四边 / 四角隐形拉伸条（WebView2 铺满客户区，系统收不到边框命中测试，自己补）
  ['n', 's', 'w', 'e', 'nw', 'ne', 'sw', 'se'].forEach(function (edge) {
    var grip = document.createElement('div');
    grip.className = 'rz rz-' + edge;
    grip.addEventListener('mousedown', function (ev) {
      if (ev.button !== 0) return;
      ev.preventDefault();
      send('resize:' + edge);
    });
    document.body.appendChild(grip);
  });
})();

// ---------- 物品悬浮提示（鼠标停在物品图标上） ----------

var TIP_DELAY = 240;
var TIP_CHARS = 140;          // 描述类文本单段上限，防止浮层撑出视口
var tipTimer = null;
var tipEl = null;
var tipCache = {};
var tipCurrentId = null;
var tipAnchor = null;
var tipPoint = null;

function fmtNum(v) {
  var n = Number(v);
  if (!isFinite(n)) return String(v);
  return Number.isInteger(n) ? String(n) : n.toFixed(1);
}

function clipText(text, limit) {
  var value = String(text || '').replace(/\s+/g, ' ').trim();
  return value.length > limit ? value.slice(0, limit) + '…' : value;
}

function ensureTipEl() {
  if (tipEl && document.body.contains(tipEl)) return tipEl;
  tipEl = document.createElement('div');
  tipEl.className = 'itemtip';
  tipEl.hidden = true;
  document.body.appendChild(tipEl);
  return tipEl;
}

function hideItemTip() {
  if (tipTimer) { clearTimeout(tipTimer); tipTimer = null; }
  tipCurrentId = null;
  tipAnchor = null;
  tipPoint = null;
  if (tipEl) tipEl.hidden = true;
}

function placeItemTip(x, y) {
  var el = ensureTipEl();
  el.hidden = false;
  el.style.left = '8px';
  el.style.top = '8px';
  var rect = el.getBoundingClientRect();
  var left = x + 16;
  var top = y + 14;
  if (left + rect.width > window.innerWidth - 8) left = Math.max(8, x - rect.width - 14);
  if (top + rect.height > window.innerHeight - 8) top = Math.max(8, y - rect.height - 12);
  el.style.left = Math.round(left) + 'px';
  el.style.top = Math.round(top) + 'px';
}

function renderItemTip(d) {
  var color = RARITY_COLORS[d.rarity] || '#e6e8ec';
  var tags = [];
  var typeText = d.type_label_cn || d.slot_label || '';
  if (typeText) tags.push('<span class="tag">' + esc(typeText) + '</span>');
  if (d.level) tags.push('<span class="tag">Lv' + d.level + '</span>');
  if (d.rarity_label) tags.push('<span class="tag" style="color:' + color + '">' + esc(d.rarity_label) + '</span>');
  if (d.usable_job) tags.push('<span class="tag">' + esc(clipText(d.usable_job, 30)) + '</span>');

  var stats = (d.stats || []).map(function (stat) {
    var value = fmtNum(stat.value);
    if (stat.add) value += '<i> +' + fmtNum(stat.add) + '</i>';
    return '<div class="tiprow"><span>' + esc(stat.label) + '</span><b>' + value + esc(stat.suffix || '') + '</b></div>';
  }).join('');

  var effects = (d.effects || []).slice(0, 6).map(function (effect) {
    return '<div class="tiprow"><span>' + esc(effect.label) + '</span><b>' + esc(clipText(effect.value, 28)) + '</b></div>';
  }).join('');

  var booster = (d.booster_items || []).slice(0, 6).map(function (entry) {
    var count = entry.min_count === entry.max_count ? String(entry.min_count) : entry.min_count + '~' + entry.max_count;
    return '<div class="tiprow"><span>' + esc(clipText(entry.name, 22)) + '</span><b>×' + esc(count) + '</b></div>';
  }).join('');

  var body = '';
  if (stats) body += '<div class="tipstats">' + stats + '</div>';
  if (effects) body += '<div class="tipsec"><div class="tipsub">效果</div>' + effects + '</div>';
  if (d.description) body += '<div class="tipdesc">' + esc(clipText(d.description, TIP_CHARS)) + '</div>';
  if (d.detail_description) body += '<div class="tipdesc">' + esc(clipText(d.detail_description, TIP_CHARS)) + '</div>';
  if (booster) body += '<div class="tipsec"><div class="tipsub">内含</div>' + booster + '</div>';
  if (d.flavor_text) body += '<div class="tipflavor">' + esc(clipText(d.flavor_text, 90)) + '</div>';

  var meta = [];
  if (d.durability) meta.push('耐久 ' + d.durability);
  if (d.weight) meta.push('重量 ' + (Math.round(d.weight / 10) / 100) + 'kg');
  if (d.price) meta.push('价格 ' + d.price);
  if (d.stack_limit > 1) meta.push('堆叠上限 ' + d.stack_limit);
  if (d.attach_type) meta.push(esc(d.attach_type));
  if (meta.length) body += '<div class="tipmeta">' + meta.join(' · ') + '</div>';

  return '<div class="tiph">' +
      '<img class="tipic" alt="" src="/api/v3/items/' + d.id + '/icon" onerror="this.classList.add(\'broken\')">' +
      '<div class="tiphead"><div class="tipname" style="color:' + color + '">' + esc(d.name || ('ID ' + d.id)) + '</div>' +
        '<div class="tiptags">' + tags.join('') + '</div></div></div>' +
    (body || '<div class="tipmsg">该物品没有可显示的信息。</div>');
}

function showItemTip(id, x, y) {
  tipTimer = null;
  var el = ensureTipEl();
  var cached = tipCache[id];
  if (cached) {
    el.innerHTML = renderItemTip(cached);
    placeItemTip(x, y);
    return;
  }
  el.innerHTML = '<div class="tipmsg">读取物品信息…</div>';
  placeItemTip(x, y);
  api('/api/v3/items/' + id).then(function (data) {
    tipCache[id] = data;
    if (tipCurrentId === id) {
      el.innerHTML = renderItemTip(data);
      placeItemTip(tipPoint ? tipPoint.x : x, tipPoint ? tipPoint.y : y);
    }
  }).catch(function (error) {
    if (tipCurrentId === id) {
      el.innerHTML = '<div class="tipmsg err">' + esc(error.message) + '</div>';
      placeItemTip(x, y);
    }
  });
}

document.addEventListener('mouseover', function (event) {
  var icon = event.target && event.target.closest ? event.target.closest('[data-tip-id]') : null;
  if (!icon) return;
  var id = icon.dataset.tipId;
  if (!id) return;
  if (tipCurrentId === id) return;
  hideItemTip();
  tipCurrentId = id;
  tipAnchor = icon;
  tipPoint = { x: event.clientX, y: event.clientY };
  tipTimer = setTimeout(function () { showItemTip(id, event.clientX, event.clientY); }, TIP_DELAY);
});

document.addEventListener('mouseout', function (event) {
  var icon = event.target && event.target.closest ? event.target.closest('[data-tip-id]') : null;
  if (!icon || !tipAnchor) return;
  if (icon === tipAnchor) hideItemTip();
});

document.addEventListener('scroll', hideItemTip, true);

// 点空白处 / 滚动列表时收起下拉勾选菜单（菜单自己滚动时不收）
document.addEventListener('click', closeDropMenus);
document.addEventListener('scroll', function (event) {
  var target = event.target;
  if (target && target.closest && target.closest('.fdrop-menu')) return;
  closeDropMenus();
}, true);
// ESC 也能收起
document.addEventListener('keydown', function (event) {
  if (event.key === 'Escape') closeDropMenus();
});

// ---------- 开发期界面热更新 ----------
// 源码目录启动时后端会暴露 /api/dev/*；CSS 直接换 link，JS/HTML 整页重载。
function initHotReload() {
  if (!window.EventSource || !window.fetch) return;
  fetch('/api/dev/status', { cache: 'no-store' }).then(function (response) {
    return response.ok ? response.json() : null;
  }).then(function (info) {
    if (!info || !info.enabled) return;
    var source = new EventSource('/api/dev/reload');
    source.onmessage = function (event) {
      var data = null;
      try { data = JSON.parse(event.data); } catch (e) { return; }
      if (!data) return;
      if (data.kind === 'css') {
        var links = document.querySelectorAll('link[rel="stylesheet"]');
        for (var i = 0; i < links.length; i++) {
          var href = links[i].getAttribute('href') || '';
          var base = href.split('?')[0];
          links[i].href = base + '?hot=' + Date.now();
        }
        return;
      }
      location.reload();
    };
  }).catch(function () { });
}

initHotReload();
renderHeadMeta();
// 启动：先拉概览（会自动恢复上次记住的账号），再按记住的角色继续加载
loadOverview().then(function () {
  if (state.account) loadCharacters();
  else renderView();
}).catch(function () { renderView(); });
