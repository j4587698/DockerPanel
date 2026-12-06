<template>
  <div class="yarp-page" v-loading="loading">
    <!-- Page Header -->
    <header class="page-header">
      <div class="header-content">
        <h1 class="page-title">{{ t('proxy.yarpManagement.pageTitle') }}</h1>
        <p class="page-subtitle">{{ t('proxy.yarpManagement.pageSubtitle') }}</p>
      </div>
      <div class="header-actions">
        <button class="btn btn-primary" @click="openCreateDialog">
          <svg class="btn-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
            <line x1="12" y1="5" x2="12" y2="19"></line>
            <line x1="5" y1="12" x2="19" y2="12"></line>
          </svg>
          {{ t('proxy.addMapping') }}
        </button>
        <button class="btn btn-secondary" @click="fetchMappings">
          <svg class="btn-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
            <polyline points="23 4 23 10 17 10"></polyline>
            <path d="M20.49 15a9 9 0 1 1-2.12-9.36L23 10"></path>
          </svg>
          {{ t('common.refresh') }}
        </button>
      </div>
    </header>

    <!-- Toolbar -->
    <div class="toolbar">
      <div class="search-box">
        <svg class="search-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
          <circle cx="11" cy="11" r="8"></circle>
          <line x1="21" y1="21" x2="16.65" y2="16.65"></line>
        </svg>
        <input v-model="search" type="text" :placeholder="t('proxy.yarpManagement.searchPlaceholder')" class="search-input" />
      </div>
      <div class="stats">
        <span class="stat"><strong>{{ mappings.length }}</strong> {{ t('proxy.yarpManagement.mappingRules') }}</span>
        <span class="stat"><strong>{{ activeMappings }}</strong> {{ t('proxy.yarpManagement.activeCount') }}</span>
      </div>
    </div>

    <!-- Data Table -->
    <el-table
      v-if="filteredMappings.length > 0"
      :data="paginatedMappings"
      style="width: 100%"
      v-loading="loading"
    >
      <el-table-column :label="t('proxy.yarpManagement.accessDomain')" min-width="280">
        <template #default="{ row }">
          <div class="td-domain">
            <div class="domain-icon">
              <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2">
                <circle cx="12" cy="12" r="10"></circle>
                <line x1="2" y1="12" x2="22" y2="12"></line>
                <path d="M12 2a15.3 15.3 0 0 1 4 10 15.3 15.3 0 0 1-4 10 15.3 15.3 0 0 1-4-10 15.3 15.3 0 0 1 4-10z"></path>
              </svg>
            </div>
            <div class="domain-info">
              <span class="domain-host">{{ row.domain }}</span>
              <code class="domain-path">{{ row.pathPrefix || '/' }}</code>
            </div>
          </div>
        </template>
      </el-table-column>

      <el-table-column :label="t('proxy.yarpManagement.backendTarget')" min-width="200" align="center">
        <template #default="{ row }">
          <code class="target-badge">
            {{ row.containerId ? `${getContainerDisplayName(row)}:${row.containerPort}` : (row.destinationAddress || 'unknown') }}
          </code>
        </template>
      </el-table-column>

      <el-table-column :label="t('proxy.yarpManagement.ssl')" width="110" align="center">
        <template #default="{ row }">
          <span class="ssl-badge" :class="{ enabled: row.enableSsl }">
            <svg viewBox="0 0 24 24" fill="currentColor" width="14" height="14">
              <rect x="3" y="11" width="18" height="11" rx="2" ry="2"></rect>
              <path d="M7 11V7a5 5 0 0 1 10 0v4"></path>
            </svg>
            {{ row.enableSsl ? 'HTTPS' : 'HTTP' }}
          </span>
        </template>
      </el-table-column>

      <el-table-column :label="t('proxy.yarpManagement.status')" width="120" align="center">
        <template #default="{ row }">
          <el-switch
            v-model="row.enabled"
            :loading="row._toggling"
            @change="toggleEnabled(row)"
            active-color="#10b981"
            inactive-color="#374151"
          />
        </template>
      </el-table-column>

      <el-table-column :label="t('proxy.yarpManagement.actions')" width="94" align="center" fixed="right">
        <template #default="{ row }">
          <div class="actions-cell">
              <el-button class="table-action-btn edit" :icon="Edit" :title="t('proxy.yarpManagement.edit')" @click="editMapping(row)" />
              <el-button class="table-action-btn danger" :icon="Delete" :title="t('proxy.yarpManagement.delete')" @click="handleDelete(row)" />
          </div>
        </template>
      </el-table-column>
    </el-table>

    <!-- Pagination -->
    <div class="pagination" v-if="totalPages > 1">
      <div class="page-info">{{ t('proxy.yarpManagement.totalItems', { count: filteredMappings.length }) }}</div>
      <div class="page-controls">
        <button class="page-btn" :disabled="currentPage === 1" @click="currentPage--">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><polyline points="15 18 9 12 15 6"></polyline></svg>
        </button>
        <span class="page-current">{{ currentPage }} / {{ totalPages }}</span>
        <button class="page-btn" :disabled="currentPage === totalPages" @click="currentPage++">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><polyline points="9 18 15 12 9 6"></polyline></svg>
        </button>
      </div>
    </div>

    <!-- Empty State -->
    <div v-if="!loading && filteredMappings.length === 0" class="empty-state">
      <div class="empty-icon">
        <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5">
          <circle cx="12" cy="12" r="10"></circle>
          <line x1="2" y1="12" x2="22" y2="12"></line>
          <path d="M12 2a15.3 15.3 0 0 1 4 10 15.3 15.3 0 0 1-4 10 15.3 15.3 0 0 1-4-10 15.3 15.3 0 0 1 4-10z"></path>
        </svg>
      </div>
      <h3 class="empty-title">{{ t('proxy.yarpManagement.noMappings') }}</h3>
      <p class="empty-desc">{{ t('proxy.yarpManagement.noMappingsDesc') }}</p>
      <button class="btn btn-primary" @click="openCreateDialog">{{ t('proxy.addMapping') }}</button>
    </div>

    <!-- Create/Edit Dialog -->
    <el-dialog v-model="showCreateDialog" :title="dialogTitle" width="520px" class="modern-dialog" @close="resetForm">
      <el-form :model="form" label-position="top">
        <el-form-item :label="t('proxy.yarpManagement.domainHost')" required>
          <el-input v-model="form.domain" :placeholder="t('proxy.yarpManagement.domainPlaceholder')" />
        </el-form-item>

        <el-row :gutter="16">
          <el-col :span="16">
            <el-form-item :label="t('proxy.yarpManagement.targetContainer')" required>
              <el-select v-model="form.containerId" :placeholder="t('proxy.yarpManagement.selectContainer')" style="width: 100%" filterable>
                <el-option :label="t('proxy.yarpManagement.hostMachine')" value="__host__" />
                <el-option v-for="c in containers" :key="c.id" :label="c.name" :value="c.id">
                  <div style="display: flex; justify-content: space-between; align-items: center; width: 100%;">
                    <span>{{ c.name }}</span>
                    <span v-if="isHostNetworkContainer(c)" style="font-size: 11px; color: #3b82f6;">host</span>
                    <span v-else-if="isContainerInPanelNetwork(c)" style="font-size: 11px; color: #10b981;">dockerpanel-network</span>
                    <span v-else style="font-size: 11px; color: #f59e0b;">{{ Object.keys(c.networkSettings?.networks || {})[0] || 'bridge' }}</span>
                  </div>
                </el-option>
                <el-option :label="t('proxy.yarpManagement.customTarget')" value="__custom__" />
              </el-select>
              <div v-if="selectedContainer && !selectedContainerInNetwork" style="color: #f59e0b; font-size: 12px; margin-top: 4px; display: flex; align-items: center; gap: 4px; line-height: 1.4;">
                <svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2"><circle cx="12" cy="12" r="10"></circle><line x1="12" y1="8" x2="12" y2="12"></line><line x1="12" y1="16" x2="12.01" y2="16"></line></svg>
                <span>{{ t('proxy.yarpManagement.notInPanelNetworkTip') }}</span>
              </div>
            </el-form-item>
          </el-col>
          <el-col :span="8">
            <el-form-item :label="t('proxy.yarpManagement.containerPortLabel')" required>
              <el-input-number v-model="form.containerPort" :min="1" :max="65535" style="width: 100%" :controls="false" />
            </el-form-item>
          </el-col>
        </el-row>

        <!-- 自定义目标地址：IP 或域名 -->
        <el-form-item v-if="form.containerId === '__custom__'" :label="t('proxy.yarpManagement.customHostLabel')" required>
          <el-input v-model="form.customHost" :placeholder="t('proxy.yarpManagement.customHostPlaceholder')" />
          <div class="form-hint">{{ t('proxy.yarpManagement.customHostHint') }}</div>
        </el-form-item>

        <el-form-item :label="t('proxy.yarpManagement.pathPrefixLabel')">
          <el-input v-model="form.pathPrefix" placeholder="/" />
        </el-form-item>

        <el-form-item :label="t('proxy.yarpManagement.sslMode')">
          <el-radio-group v-model="sslMode">
            <el-radio-button value="none">{{ t('proxy.yarpManagement.sslModeNone') }}</el-radio-button>
            <el-radio-button value="existing">{{ t('proxy.yarpManagement.sslModeExisting') }}</el-radio-button>
            <el-radio-button value="auto">{{ t('proxy.yarpManagement.sslModeAuto') }}</el-radio-button>
          </el-radio-group>
        </el-form-item>
        <el-form-item :label="t('proxy.yarpManagement.bindCertificate')" v-if="sslMode === 'existing'">
          <el-select v-model="form.certificateId" :placeholder="t('proxy.yarpManagement.selectCertificate')" style="width: 100%" clearable filterable>
            <el-option v-for="cert in certificates" :key="cert.id" :label="getCertLabel(cert)" :value="cert.id" />
          </el-select>
        </el-form-item>
        <el-form-item :label="t('proxy.yarpManagement.selectAcmeAccount')" v-if="sslMode === 'auto'" required>
          <el-select v-model="form.accountId" :placeholder="t('proxy.yarpManagement.selectAcmeAccountPlaceholder')" style="width: 100%">
            <el-option v-for="acc in accounts" :key="acc.id" :label="`${acc.email} (${acc.provider})`" :value="acc.id" />
          </el-select>
          <div v-if="accounts.length === 0" style="color: var(--el-color-warning); font-size: 12px; margin-top: 4px;">
            {{ t('proxy.yarpManagement.noAvailableAccount') }}
          </div>
        </el-form-item>

        <!-- 高级设置 -->
        <div class="advanced-settings-toggle" @click="showAdvanced = !showAdvanced">
          <span>{{ showAdvanced ? t('common.hideAdvanced', '隐藏高级设置') : t('common.showAdvanced', '显示高级设置') }}</span>
          <svg :class="{ 'rotate': showAdvanced }" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" width="16" height="16">
            <polyline points="6 9 12 15 18 9"></polyline>
          </svg>
        </div>

        <div v-show="showAdvanced" class="advanced-settings">
          <el-form-item :label="t('proxy.yarpManagement.forceHttps', '强制 HTTPS 跳转')">
            <el-switch v-model="form.forceHttps" />
            <div class="form-help">{{ t('proxy.yarpManagement.forceHttpsHelp', '开启后，访问 HTTP 会自动跳转到 HTTPS (推荐绑证书后开启)') }}</div>
          </el-form-item>
          
          <el-row :gutter="16">
            <el-col :span="12">
              <el-form-item :label="t('proxy.yarpManagement.activityTimeout', '空闲超时 (秒)')">
                <el-input-number v-model="form.activityTimeoutSeconds" :min="0" :step="10" :placeholder="t('proxy.yarpManagement.timeoutHelp', '留空 = 不限')" style="width: 100%" :controls="false" />
                <div class="form-help">{{ t('proxy.yarpManagement.timeoutHelp', '超过此时间无数据即断开；留空/0 = 不限（默认，透传流式用）') }}</div>
              </el-form-item>
            </el-col>
            <el-col :span="12">
              <el-form-item :label="t('proxy.yarpManagement.requestTimeout', '请求总超时 (秒)')">
                <el-input-number v-model="form.requestTimeoutSeconds" :min="0" :step="10" :placeholder="t('proxy.yarpManagement.requestTimeoutPlaceholder', '留空 = 不限')" style="width: 100%" :controls="false" />
                <div class="form-help">{{ t('proxy.yarpManagement.requestTimeoutHelp', '整个请求（含响应体传输）的总时限；留空 = 不限制，与 nginx 默认一致') }}</div>
              </el-form-item>
            </el-col>
          </el-row>
          <el-form-item :label="t('proxy.yarpManagement.httpVersion', '后端 HTTP 版本')">
            <el-select v-model="form.httpVersion" :placeholder="t('common.default', '自动')" style="width: 100%" clearable>
              <el-option label="HTTP/1.1" value="1.1" />
              <el-option label="HTTP/2" value="2" />
            </el-select>
          </el-form-item>
        </div>
      </el-form>
      <template #footer>
        <div class="dialog-footer">
          <el-button @click="showCreateDialog = false">{{ t('proxy.yarpManagement.cancel') }}</el-button>
          <el-button type="primary" @click="handleSubmit">{{ isEditing ? t('proxy.yarpManagement.updateSubmit') : t('proxy.yarpManagement.submit') }}</el-button>
        </div>
      </template>
    </el-dialog>
  </div>
</template>

<script setup lang="ts">
import { ref, computed, onMounted, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Edit, Delete } from '@element-plus/icons-vue'
import { yarpApi } from '@/api/yarp'
import { certificateApi, type Certificate } from '@/api/certificate'
import { acmeApi } from '@/api/acme'
import { networkApi } from '@/api/network'
import type { AcmeAccount } from '@/api/certificate'
import { useContainersStore } from '@/stores/containers'
import { useSettingsStore } from '@/stores/settings'

const { t } = useI18n()

const containerStore = useContainersStore()
const settingsStore = useSettingsStore()
const loading = ref(false)
const search = ref('')
const mappings = ref<any[]>([])
const certificates = ref<Certificate[]>([])
const accounts = ref<AcmeAccount[]>([])
const showCreateDialog = ref(false)
const editingMappingId = ref<string | null>(null)
const currentPage = ref(1)
const pageSize = computed(() => settingsStore.defaultPageSize)
const sslMode = ref<'none' | 'existing' | 'auto'>('none')
const showAdvanced = ref(false)

const form = ref({
  domain: '',
  containerId: '',
  destinationAddress: '',
  customHost: '',
  containerPort: 80,
  pathPrefix: '/',
  enableSsl: false,
  certificateId: '',
  accountId: '',
  autoRequestCertificate: false,
  enabled: true,
  protocol: 'http',
  priority: 100,
  forceHttps: false,
  activityTimeoutSeconds: undefined as number | undefined,
  requestTimeoutSeconds: undefined as number | undefined,
  httpVersion: ''
})

const containers = computed(() => containerStore.containers)
const activeMappings = computed(() => mappings.value.filter(m => m.enabled).length)
const isEditing = computed(() => Boolean(editingMappingId.value))
const dialogTitle = computed(() => isEditing.value ? t('proxy.yarpManagement.editDialogTitle') : t('proxy.yarpManagement.createDialogTitle'))

const isHostNetworkContainer = (c: any): boolean => {
  if (!c) return false
  const mode = String(c.hostConfig?.networkMode ?? c.hostConfig?.NetworkMode ?? '').toLowerCase()
  if (mode === 'host') return true
  const networks = c.networkSettings?.networks
  return Boolean(networks && Object.keys(networks).length === 1 && 'host' in networks)
}

const isContainerInPanelNetwork = (c: any): boolean => {
  if (!c) return false
  const networks = c.networkSettings?.networks
  if (!networks) return false
  return 'dockerpanel-network' in networks || Object.keys(networks).some(k => k.includes('dockerpanel'))
}

const selectedContainer = computed(() => {
  if (!form.value.containerId) return null
  return containers.value.find(c => c.id === form.value.containerId)
})

const selectedContainerInNetwork = computed(() => {
  if (!selectedContainer.value) return true
  return isHostNetworkContainer(selectedContainer.value) || isContainerInPanelNetwork(selectedContainer.value)
})

const filteredMappings = computed(() => {
  if (!search.value) return mappings.value
  return mappings.value.filter(m => 
    m.domain.toLowerCase().includes(search.value.toLowerCase()) ||
    (m.containerName || '').toLowerCase().includes(search.value.toLowerCase())
  )
})

const totalPages = computed(() => Math.ceil(filteredMappings.value.length / pageSize.value))
const paginatedMappings = computed(() => {
  const start = (currentPage.value - 1) * pageSize.value
  return filteredMappings.value.slice(start, start + pageSize.value)
})

watch(search, () => { currentPage.value = 1 })
watch(pageSize, () => { currentPage.value = 1 })

const getContainerDisplayName = (mapping: any) => {
  // 优先使用 containerName
  if (mapping.containerName) return mapping.containerName

  const containerId = String(mapping.containerId || '')

  // 自定义地址 / 本机映射没有 containerId，直接显示目标地址的主机部分
  if (!containerId && mapping.destinationAddress) {
    return mapping.destinationAddress
  }

  // 从容器列表中查找（支持长短ID匹配）
  const container = containers.value.find(c => {
    const cId = String(c.id || '')
    return cId === containerId || 
           cId.startsWith(containerId) ||
           containerId.startsWith(cId)
  })
  if (container && container.name) return container.name
  
  // 最后显示 ID 前12位（短ID格式）
  return containerId.length > 12 ? containerId.substring(0, 12) : containerId || 'unknown'
}

const fetchMappings = async () => {
  loading.value = true
  try {
    const res = await yarpApi.getDomainMappings()
    mappings.value = Array.isArray(res) ? res : []
  } finally { loading.value = false }
}

const fetchCertificates = async () => {
  try {
    const [certsRes, accountsRes] = await Promise.all([
      certificateApi.getCertificates({ status: 'valid', pageSize: settingsStore.defaultPageSize }),
      acmeApi.getAccounts()
    ])
    // Handle both AxiosResponse and raw data formats
    const data = (certsRes as any)?.data || certsRes
    certificates.value = data?.items || []
    accounts.value = (accountsRes as any)?.data || accountsRes || []
  } catch (e) {
    console.error('Failed to fetch certificates:', e)
    certificates.value = []
    accounts.value = []
  }
}

const getCertLabel = (cert: Certificate) => {
  const domains = cert.domains?.join(', ') || cert.id
  return domains.length > 40 ? domains.substring(0, 40) + '...' : domains
}

const handleSubmit = async () => {
  if (!form.value.domain || !form.value.containerId) return

  const isHost = form.value.containerId === '__host__'
  const isCustom = form.value.containerId === '__custom__'
  const container = !isHost && !isCustom ? containers.value.find(c => c.id === form.value.containerId) : undefined

  if (container && !isHostNetworkContainer(container) && !isContainerInPanelNetwork(container)) {
    try {
      await ElMessageBox.confirm(
        t('proxy.yarpManagement.joinNetworkConfirmMsg', { name: container.name || container.id.substring(0, 12) }),
        t('proxy.yarpManagement.joinNetworkConfirmTitle'),
        {
          confirmButtonText: t('proxy.yarpManagement.joinNetworkAndSubmit'),
          cancelButtonText: t('common.cancel'),
          type: 'warning'
        }
      )

      // 确认后先主动尝试前端调用网络连接接口
      try {
        const networks = await networkApi.getNetworks()
        const panelNet = Array.isArray(networks) ? networks.find((n: any) => n.name === 'dockerpanel-network') : null
        if (panelNet) {
          await networkApi.connectContainerToNetwork(panelNet.id, container.id, {
            aliases: container.name ? [container.name] : []
          })
          ElMessage.success(t('proxy.yarpManagement.joinedNetworkSuccess', { name: container.name }))
          await containerStore.fetchContainers({ silent: true })
        }
      } catch (netErr) {
        console.warn('Frontend network connect fallback to backend:', netErr)
      }
    } catch {
      // 用户取消
      return
    }
  }

  try {
    // 构造目标地址：本机（宿主机）/ 本地容器 / 自定义主机 三种来源
    let destinationAddr = ''
    let containerName = ''
    if (isHost) {
      // 面板运行在容器中，通过 host-gateway 访问宿主机（compose 已配置 extra_hosts）
      destinationAddr = `host.docker.internal:${form.value.containerPort}`
      containerName = t('proxy.yarpManagement.hostMachine')
    } else if (isCustom) {
      const host = (form.value.customHost || '').trim()
      if (!host) {
        ElMessage.warning(t('proxy.yarpManagement.customHostRequired'))
        return
      }
      // 回环地址在容器内指向面板自身，几乎必然不是用户意图
      if (host === '127.0.0.1' || host === 'localhost' || host === '::1' || host.startsWith('127.')) {
        ElMessage.warning(t('proxy.yarpManagement.customHostNoLoopback'))
        return
      }
      destinationAddr = `${host}:${form.value.containerPort}`
    } else {
      if (!container) return
      containerName = container.name
      // host 网络容器不在 dockerpanel-network 中，无法通过容器名 DNS 访问，必须通过宿主机网关访问
      destinationAddr = isHostNetworkContainer(container)
        ? `host.docker.internal:${form.value.containerPort}`
        : `${container.name}:${form.value.containerPort}`
    }

    const payload = {
      ...form.value,
      // 哨兵值（__host__/__custom__）仅用于选择器，不入库
      containerId: isHost || isCustom ? '' : form.value.containerId,
      containerName,
      destinationAddress: destinationAddr,
      enableSsl: sslMode.value !== 'none',
      autoRequestCertificate: sslMode.value === 'auto',
      updateAdvancedSettings: true
    }

    const response = isEditing.value
      ? await yarpApi.updateDomainMapping(editingMappingId.value!, payload) as any
      : await yarpApi.createDomainMapping(payload) as any

    // 处理响应
    if (response?.certificateRequested) {
      ElMessage.warning(response.message || t('proxy.yarpManagement.certificateRequested'))
    } else {
      ElMessage.success(response?.message || (isEditing.value ? t('proxy.yarpManagement.updateSuccess') : t('proxy.yarpManagement.createSuccess')))
    }

    showCreateDialog.value = false
    resetForm()
    fetchMappings()
  } catch { ElMessage.error(isEditing.value ? t('proxy.yarpManagement.updateFailed') : t('proxy.yarpManagement.createFailed')) }
}

const resetForm = () => {
  editingMappingId.value = null
  form.value = { 
    domain: '', 
    containerId: '', 
    destinationAddress: '',
    customHost: '',
    containerPort: 80, 
    pathPrefix: '/', 
    enableSsl: false, 
    certificateId: '',
    accountId: '',
    autoRequestCertificate: false,
    enabled: true,
    protocol: 'http', 
    priority: 100,
    forceHttps: false,
    activityTimeoutSeconds: undefined,
    requestTimeoutSeconds: undefined,
    httpVersion: ''
  }
  sslMode.value = 'none'
  showAdvanced.value = false
}

const openCreateDialog = () => {
  resetForm()
  showCreateDialog.value = true
}

const editMapping = (row: any) => {
  editingMappingId.value = row.id

  // 回显目标：本机 / 容器 / 自定义地址 三种来源反推选择器值
  const addr: string = row.destinationAddress || ''
  const hostPart = addr.split(':')[0] || ''
  const portPart = Number(addr.split(':')[1]) || 0
  let containerId: string = row.containerId || ''
  let customHost = ''
  // 哨兵值（历史数据或重复编辑）一律走地址反推
  if (containerId === '__host__' || containerId === '__custom__') containerId = ''
  if (!containerId) {
    if (hostPart === 'host.docker.internal') {
      containerId = '__host__'
    } else {
      const matched = containers.value.find(c => c.name === hostPart)
      if (matched) {
        containerId = matched.id
      } else if (hostPart) {
        containerId = '__custom__'
        customHost = hostPart
      }
    }
  }

  form.value = {
    domain: row.domain || '',
    containerId,
    destinationAddress: addr,
    customHost,
    containerPort: row.containerPort || portPart || 80,
    pathPrefix: row.pathPrefix || '/',
    enableSsl: Boolean(row.enableSsl),
    certificateId: row.certificateId || '',
    accountId: row.accountId || '',
    autoRequestCertificate: Boolean(row.autoRequestCertificate),
    enabled: row.enabled ?? true,
    protocol: row.protocol || 'http',
    priority: row.priority ?? 100,
    forceHttps: row.forceHttps ?? false,
    activityTimeoutSeconds: row.activityTimeoutSeconds,
    requestTimeoutSeconds: row.requestTimeoutSeconds,
    httpVersion: row.httpVersion || ''
  }
  sslMode.value = row.autoRequestCertificate ? 'auto' : (row.enableSsl ? 'existing' : 'none')
  showAdvanced.value = form.value.forceHttps || (form.value.activityTimeoutSeconds !== undefined && form.value.activityTimeoutSeconds !== null) || (form.value.requestTimeoutSeconds !== undefined && form.value.requestTimeoutSeconds !== null) || !!form.value.httpVersion
  showCreateDialog.value = true
}

const handleDelete = (row: any) => {
  ElMessageBox.confirm(t('proxy.yarpManagement.deleteConfirm', { domain: row.domain })).then(async () => {
    await yarpApi.deleteDomainMapping(row.id)
    ElMessage.success(t('proxy.yarpManagement.deleted'))
    fetchMappings()
  })
}

const toggleEnabled = async (mapping: any) => {
  const previousValue = !mapping.enabled
  mapping._toggling = true
  try {
    await yarpApi.toggleMappingEnabled(mapping.id, mapping.enabled)
    ElMessage.success(t('proxy.yarpManagement.toggleSuccess'))
  } catch {
    mapping.enabled = previousValue
    ElMessage.error(t('proxy.yarpManagement.toggleFailed'))
  } finally {
    mapping._toggling = false
  }
}

onMounted(() => {
  fetchMappings()
  fetchCertificates()
  // 反代目标只能是面板宿主机的本地容器（域名映射用本地网桥的容器名寻址），固定拉取本地节点
  containerStore.fetchContainers({ all: true, nodeId: 'local' })
})
</script>

<style scoped>

.yarp-page {
  padding: 24px 32px;
  max-width: 1600px;
  margin: 0 auto;
}

.page-header {
  display: flex;
  justify-content: space-between;
    align-items: flex-start;
    margin-bottom: 24px;
  }
  
  .page-subtitle { margin: 6px 0 0 0; color: var(--text-muted); font-size: 14px; }
.header-actions { display: flex; gap: 10px; }

.btn-icon { width: 16px; height: 16px; }

.toolbar {
  display: flex;
  align-items: center;
  gap: 12px;
  margin-bottom: 16px;
  padding: 12px 16px;
  background: var(--bg-surface);
  border-radius: 12px;
  border: 1px solid var(--border-color);
}

.search-box {
  display: flex;
  align-items: center;
  gap: 8px;
  flex: 1;
  max-width: 320px;
  padding: 8px 12px;
  background: var(--bg-glass-dark);
  border-radius: 8px;
  border: 1px solid var(--border-color);
}

.search-icon { width: 16px; height: 16px; color: var(--text-muted); }
.search-input { flex: 1; border: none; background: transparent; outline: none; font-size: 13px; }

.stats { display: flex; gap: 16px; margin-left: auto; font-size: 13px; color: var(--text-muted); }
.stats strong { color: var(--text-main); }

.data-table {
  background: var(--bg-surface);
  border-radius: 12px;
  border: 1px solid var(--border-color);
  overflow: hidden;
  overflow-x: auto;
}

.td-domain { display: flex; align-items: center; gap: 12px; }

.domain-icon {
  width: 36px;
  height: 36px;
  border-radius: 8px;
  background: linear-gradient(135deg, #10b981, #059669);
  display: flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}

.domain-icon svg { width: 18px; height: 18px; color: #fff; }

.domain-info { display: flex; flex-direction: column; gap: 2px; }
.domain-host { font-weight: 600; font-size: 14px; color: var(--text-main); }
.domain-path { font-size: 11px; font-family: 'JetBrains Mono', monospace; color: var(--text-muted); }

.target-badge {
  font-family: 'JetBrains Mono', monospace;
  font-size: 12px;
  padding: 4px 10px;
  background: var(--bg-subtle);
  border-radius: 6px;
  color: var(--text-secondary);
}

.ssl-badge {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 11px;
  padding: 4px 8px;
  border-radius: 6px;
  background: var(--bg-subtle);
  color: var(--text-muted);
}

.ssl-badge.enabled {
  background: rgba(16, 185, 129, 0.1);
  color: #059669;
}

.status-badge {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  font-weight: 500;
}

.status-dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
}

.status-badge.active .status-dot { background: #10b981; box-shadow: 0 0 6px rgba(16, 185, 129, 0.5); }
.status-badge.inactive .status-dot { background: var(--text-muted); }
.status-badge.active { color: #059669; }
.status-badge.inactive { color: var(--text-muted); }

.td-actions { display: flex; gap: 4px; justify-content: center; width: 100%; }
.th-actions { text-align: center; }







.pagination {
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 16px 0;
  font-size: 13px;
  color: var(--text-muted);
}

.page-controls { display: flex; align-items: center; gap: 8px; }
.page-current { font-weight: 500; }

.page-btn {
  width: 32px;
  height: 32px;
  border-radius: 6px;
  border: 1px solid var(--border-color);
  background: var(--bg-surface);
  display: flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  color: var(--text-muted);
}

.page-btn svg { width: 16px; height: 16px; }
.page-btn:hover:not(:disabled) { border-color: #10b981; color: #10b981; }
.page-btn:disabled { opacity: 0.4; cursor: not-allowed; }

.empty-state {
  display: flex;
  flex-direction: column;
  align-items: center;
  padding: 60px 40px;
  text-align: center;
}

.empty-icon { width: 64px; height: 64px; margin-bottom: 16px; color: var(--text-secondary); }
.empty-title { font-size: 18px; font-weight: 600; color: var(--text-secondary); margin: 0 0 8px 0; }
.empty-desc { font-size: 14px; color: var(--text-muted); margin: 0 0 24px 0; }

.modern-dialog :deep(.el-dialog__footer) { display: flex; gap: 10px; justify-content: flex-end; }

.dialog-footer {
  display: flex;
  justify-content: flex-end;
  gap: 12px;
}

.advanced-settings-toggle {
  display: flex;
  align-items: center;
  gap: 8px;
  color: var(--text-muted);
  font-size: 13px;
  cursor: pointer;
  padding: 8px 0;
  margin-top: 8px;
  user-select: none;
  transition: color 0.2s;
}

.advanced-settings-toggle:hover {
  color: var(--el-color-primary);
}

.advanced-settings-toggle svg {
  transition: transform 0.2s;
}

.advanced-settings-toggle svg.rotate {
  transform: rotate(180deg);
}

.advanced-settings {
  margin-top: 16px;
  padding: 16px;
  background: var(--bg-subtle);
  border-radius: 8px;
  border: 1px solid var(--border-color);
}

.form-help {
  font-size: 12px;
  color: var(--text-muted);
  line-height: 1.4;
  margin-top: 4px;
}

@media (max-width: 1024px) {
}

@media (max-width: 768px) {
  .yarp-page { padding: 16px; }
  .page-header { flex-direction: column; gap: 12px; }
  .toolbar { flex-wrap: wrap; }
  .search-box { max-width: none; width: 100%; }
  .stats { width: 100%; justify-content: center; }
  .pagination { flex-direction: column; gap: 8px; align-items: center; }
}

@media (max-width: 480px) {
  .yarp-page { padding: 12px; }
  .domain-icon { width: 30px; height: 30px; }
  .domain-host { font-size: 13px; }
}


</style>

<style>

/* === Dark Mode === */
html.dark .toolbar, html.dark .data-table { background: #1e293b; border-color: rgba(255, 255, 255, 0.1); }
html.dark .search-box { background: #0f172a; border-color: rgba(255, 255, 255, 0.1); }
html.dark .search-input { color: #f1f5f9; }
html.dark .domain-host { color: #f1f5f9; }
html.dark .stats strong { color: #f1f5f9; }
html.dark .target-badge, html.dark .ssl-badge { background: rgba(255, 255, 255, 0.1); }
html.dark .page-btn { background: #1e293b; border-color: rgba(255, 255, 255, 0.1); }

</style>