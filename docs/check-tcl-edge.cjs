// 在后端发布目录用随附的 Playwright Node 执行。仅测试本机，不读取业务配置。
const fs = require('node:fs')
const path = require('node:path')
const os = require('node:os')
const {randomUUID} = require('node:crypto')
const chrome = process.argv.includes('--chrome')
const channel = chrome ? 'chrome' : 'msedge'
const name = chrome ? 'Google Chrome' : 'Microsoft Edge'
let stage = '启动'
function step(name) { stage = name; console.log('>', name) }
async function check() {
  step('加载发布目录中的 Playwright')
  const {chromium} = require(path.resolve('.playwright/package'))
  console.log('Node',process.version,process.arch)
  step('检测临时目录写入和清理')
  const probe = path.join(os.tmpdir(), 'tcl-probe-' + randomUUID())
  fs.mkdirSync(probe)
  fs.rmdirSync(probe)
  step('检测 ' + name + ' 安装位置')
  for (const root of ['ProgramFiles(x86)','ProgramFiles','LOCALAPPDATA']) {
    const exe = process.env[root] && path.join(process.env[root], ...(chrome ? ['Google','Chrome','Application','chrome.exe'] : ['Microsoft','Edge','Application','msedge.exe']))
    console.log(root, exe && fs.existsSync(exe) ? '可见' : '未找到或不可见')
  }
  step('使用 ' + channel + ' 通道启动无界面浏览器')
  const browser = await chromium.launch({channel,headless:true,timeout:20000})
  try {
    console.log(name, browser.version())
    step('创建独立会话')
    const context = await browser.newContext()
    step('打开本地空白页')
    const page = await context.newPage()
    await page.setContent('<title>TCL IoT</title>')
    if (await page.title() !== 'TCL IoT') throw Error('page check failed')
    console.log('PASS 当前账号可以启动 ' + name + ' 并创建页面')
  } finally { await browser.close() }
}
check().catch(e=>{
  const msg=String(e.message)
  console.error('FAIL',stage,e.name)
  for (const code of new Set(msg.match(/ENOENT|EPERM|EACCES|ENOSPC|mkdtemp|exitCode=-?\d+|0x[0-9a-f]{8}|distribution.+?not found|executable doesn't exist|access is denied|browser has been closed|remote debugging|拒绝访问/gi) || [])) {
    console.error(code.toLowerCase().startsWith('distribution') ? name + ' distribution not found' : code)
  }
  process.exitCode=1
})
