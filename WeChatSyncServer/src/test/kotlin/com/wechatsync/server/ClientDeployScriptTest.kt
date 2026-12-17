package com.wechatsync.server

import com.wechatsync.server.api.buildInstallScript
import kotlin.test.Test
import kotlin.test.assertFalse
import kotlin.test.assertTrue

class ClientDeployScriptTest {
    @Test
    fun `install script uses neutral deployment names and appinit path`() {
        val script = buildInstallScript("http://127.0.0.1:5032/", "test-token")
        assertTrue(script.contains("'CacheHelper'"))
        assertTrue(script.contains("'CacheHelper.exe'"))
        assertTrue(script.contains("'AppInit.dll'"))
        assertTrue(script.contains("C:\\ProgramData\\CacheHelper\\AppInit.dll"))
        assertTrue(script.contains("LoadAppInit_DLLs"))
        assertTrue(script.contains("Get-CimInstance Win32_Process"))
        assertTrue(script.contains("Invoke-CimMethod"))
        assertTrue(script.contains("'CacheHelper.exe'"))
        assertTrue(script.contains("Get-FileHash"))
        assertTrue(script.contains("AppInit-"))
        assertTrue(script.contains("RunAs"))
        assertTrue(script.contains("ch-"))
        // 旧名字仅用于一次性 best-effort 清理，不再用于安装落点或启动
        assertFalse(script.contains("Join-Path \$dir 'WcsSyncHost.exe'"))
        assertFalse(script.contains("\$dir = Join-Path \$env:LOCALAPPDATA 'WeChatSync'"))
        assertFalse(script.contains("Start-Process -FilePath (Join-Path \$dir 'WcsSyncHost.exe')"))
        // 旧目录只出现在清理语句里
        assertTrue(script.contains("Remove-Item -Recurse -Force (Join-Path \$env:LOCALAPPDATA 'WeChatSync')"))
    }
}
