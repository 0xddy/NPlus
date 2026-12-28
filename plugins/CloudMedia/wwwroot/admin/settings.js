import {
  badge,
  button,
  contentCard,
  controlRow,
  createSaveBar,
  errorMessage,
  formatTimeOnly,
  inlineAlert,
  node,
  npCheck,
  renderCardSkeleton,
  setButtonLoading,
  svgIcon,
  switchRow,
} from "./shared.js";

const PROVIDER_GUIDANCE = {
  "cloudflare-r2": {
    endpointHelp: "R2 控制台获取的 S3 API 地址。",
    regionHelp: "固定填写 auto。",
    bucketPlaceholder: "my-r2-bucket",
    bucketHelp: "",
  },
  "aws-s3": {
    endpointHelp: "留空即可按地域自动解析官方端点。",
    regionHelp: "如 us-east-1、ap-northeast-1。",
    bucketPlaceholder: "my-s3-bucket",
    bucketHelp: "",
  },
  "aliyun-oss": {
    endpointHelp: "如 https://oss-cn-hangzhou.aliyuncs.com。",
    regionHelp: "如 cn-hangzhou、cn-shanghai。",
    bucketPlaceholder: "my-oss-bucket",
    bucketHelp: "",
  },
  "tencent-cos": {
    endpointHelp: "如 https://cos.ap-guangzhou.myqcloud.com。",
    regionHelp: "如 ap-guangzhou、ap-shanghai。",
    bucketPlaceholder: "mybucket-1250000000",
    bucketHelp: "须包含末尾 APPID（如 -1250000000）。",
  },
  "qiniu-kodo": {
    endpointHelp: "如 https://s3.cn-east-1.qiniucs.com。",
    regionHelp: "如 cn-east-1、cn-south-1。",
    bucketPlaceholder: "my-kodo-bucket",
    bucketHelp: "",
  },
  minio: {
    endpointHelp: "如 https://s3.example.com 或 http://127.0.0.1:9000。",
    regionHelp: "默认 us-east-1。",
    bucketPlaceholder: "media",
    bucketHelp: "",
  },
  "custom-s3": {
    endpointHelp: "填写完整的 S3 兼容接口地址。",
    regionHelp: "按服务商要求填写，默认 us-east-1。",
    bucketPlaceholder: "my-bucket",
    bucketHelp: "",
  },
};

export function createSettingsTab({
  container,
  req,
  locale,
  canManage,
  isDestroyed,
  clearNotice,
  showNotice,
  navigate,
  onSettingsSaved = null,
}) {
  let mounted = false;
  let isDirty = false;
  let loadSeq = 0;
  let refreshCleanState = null;

  async function load() {
    if (mounted) {
      if (!isDirty && refreshCleanState) {
        refreshCleanState().catch(() => {});
      }
      return;
    }

    const seq = ++loadSeq;
    container.replaceChildren(
      renderCardSkeleton("存储连接配置", 5),
      renderCardSkeleton("公开交付与同步策略", 3)
    );

    let state;
    try {
      state = await req("/settings");
    } catch (e) {
      if (!isDestroyed() && seq === loadSeq) {
        container.replaceChildren();
        showNotice(errorMessage(e), "danger");
      }
      return;
    }
    if (isDestroyed() || seq !== loadSeq) return;
    mounted = true;

    const presets = state.presets || [];
    const presetsById = new Map(presets.map((p) => [p.id, p]));
    const env = state.envOverrides || {};

    const form = node("form", "cm-form");
    const testResultHost = node("div", "cm-stack cm-slot");
    container.replaceChildren(form, testResultHost);

    // 卡片 1: 存储连接配置
    const enabledRow = switchRow("启用云存储", "cm-enabled", state.enabled, !canManage);

    const providerSelect = node("select", "np-select cm-mid-input");
    providerSelect.id = "cm-provider";
    providerSelect.disabled = !canManage;
    for (const p of presets) {
      const opt = document.createElement("option");
      opt.value = p.id;
      opt.textContent = p.name;
      opt.selected = p.id === state.provider;
      providerSelect.append(opt);
    }

    const endpointInput = node("input", "np-input cm-wide-input");
    endpointInput.id = "cm-endpoint";
    endpointInput.value = state.endpoint || "";
    endpointInput.autocomplete = "off";
    endpointInput.disabled = !canManage || Boolean(env.endpoint);

    const regionInput = node("input", "np-input cm-mid-input");
    regionInput.id = "cm-region";
    regionInput.value = state.region || "";
    regionInput.autocomplete = "off";
    regionInput.disabled = !canManage;

    const bucketInput = node("input", "np-input cm-mid-input");
    bucketInput.id = "cm-bucket";
    bucketInput.value = state.bucket || "";
    bucketInput.autocomplete = "off";
    bucketInput.disabled = !canManage || Boolean(env.bucket);

    const accessKeyInput = node("input", "np-input cm-wide-input");
    accessKeyInput.id = "cm-access-key";
    accessKeyInput.value = state.accessKeyId || "";
    accessKeyInput.autocomplete = "off";
    accessKeyInput.disabled = !canManage || Boolean(env.accessKeyId);

    const secretInput = node("input", "np-input cm-wide-input");
    secretInput.id = "cm-secret-key";
    secretInput.type = "text";
    secretInput.value = state.secretAccessKey || "";
    secretInput.placeholder = "请输入 Secret Access Key";
    secretInput.autocomplete = "off";
    secretInput.disabled = !canManage || Boolean(env.secretAccessKey);

    const prefixInput = node("input", "np-input cm-mid-input");
    prefixInput.id = "cm-prefix";
    prefixInput.value = state.keyPrefix || "";
    prefixInput.placeholder = "uploads（选填，留空存桶根目录）";
    prefixInput.autocomplete = "off";
    prefixInput.disabled = !canManage;

    const pathStyleCheck = npCheck("cm-path-style", "使用路径风格访问（Path-Style）", state.forcePathStyle, {
      disabled: !canManage,
      help: "适用于 Cloudflare R2、MinIO 等兼容端点；阿里云 OSS 与 Amazon S3 通常保持关闭。",
    });
    const chunkCheck = npCheck("cm-chunk", "启用分块传输编码", state.useChunkEncoding, {
      disabled: !canManage,
      help: "仅标准 Amazon S3 推荐开启，多数第三方 S3 兼容服务商需关闭。",
    });
    const disablePayloadCheck = npCheck("cm-no-payload-sign", "跳过请求体签名", state.disablePayloadSigning, {
      disabled: !canManage,
      help: "Cloudflare R2 推荐开启以兼容流式上传。",
    });
    const disableChecksumCheck = npCheck("cm-compat-checksum", "按需计算校验和（兼容模式）", state.disableDefaultChecksumValidation, {
      disabled: !canManage,
      help: "非 AWS 服务商建议保持开启，避免新版协议头校验报错。",
    });
    const condPutCheck = npCheck("cm-cond-put", "启用条件创建防覆盖", state.supportsConditionalPut, {
      disabled: !canManage,
      help: "Amazon S3 与 Cloudflare R2 支持，避免首次上传意外覆盖桶内已有同名文件。",
    });

    const aclSelect = node("select", "np-select cm-mid-input");
    aclSelect.id = "cm-acl";
    aclSelect.disabled = !canManage;
    for (const [v, lbl] of [
      ["none", "不发送 ACL 请求头（推荐）"],
      ["public-read", "公开读（public-read）"],
      ["private", "私有（private）"],
    ]) {
      const opt = document.createElement("option");
      opt.value = v;
      opt.textContent = lbl;
      opt.selected = state.objectAcl === v;
      aclSelect.append(opt);
    }

    const connStatusBadge = badge("", "");
    function updateHeaderBadge() {
      const pName = presetsById.get(state.provider)?.name || state.provider;
      if (state.enabled) {
        connStatusBadge.className = "np-badge np-badge--success";
        connStatusBadge.textContent = `运行中 · ${pName}`;
      } else if (state.bucket && state.accessKeyId && state.secretAccessKey && state.publicBaseUrl) {
        connStatusBadge.className = "np-badge np-badge--warning";
        connStatusBadge.textContent = `已配置未启用 · ${pName}`;
      } else {
        connStatusBadge.className = "np-badge";
        connStatusBadge.textContent = "待配置";
      }
    }

    const envBadge = () => badge("环境变量托管", "info");

    const providerRow = controlRow("云存储服务商", providerSelect);
    const endpointRow = controlRow("服务端点（Endpoint）", endpointInput, "", env.endpoint ? envBadge() : null);
    const regionRow = controlRow("地域（Region）", regionInput);
    const bucketRow = controlRow("存储桶（Bucket）", bucketInput, "", env.bucket ? envBadge() : null);
    const accessKeyRow = controlRow(
      "Access Key ID",
      accessKeyInput,
      env.accessKeyId ? "由服务器环境变量托管（只读）。" : "",
      env.accessKeyId ? envBadge() : null
    );
    const secretRow = controlRow(
      "Secret Access Key",
      secretInput,
      env.secretAccessKey ? "由服务器环境变量托管（只读）。" : "数据库内加密存储。",
      env.secretAccessKey ? envBadge() : null
    );
    const prefixRow = controlRow("对象路径前缀", prefixInput);

    const advStatusBadge = badge("服务商默认", "");
    const resetAdvBtn = button("恢复当前服务商推荐值", "link", "button", "xs");
    resetAdvBtn.disabled = !canManage;
    const advFoot = node("div", "cm-adv-box__foot");
    advFoot.append(resetAdvBtn);

    function isMatchingPreset(p) {
      if (!p) return true;
      return (
        pathStyleCheck.input.checked === Boolean(p.forcePathStyle) &&
        chunkCheck.input.checked === Boolean(p.useChunkEncoding) &&
        disablePayloadCheck.input.checked === Boolean(p.disablePayloadSigning) &&
        disableChecksumCheck.input.checked === Boolean(p.disableDefaultChecksumValidation) &&
        condPutCheck.input.checked === Boolean(p.supportsConditionalPut) &&
        aclSelect.value === p.defaultAcl
      );
    }

    function syncProviderHints() {
      const p = presetsById.get(providerSelect.value) || presets[0];
      if (!p) return;
      const guide = PROVIDER_GUIDANCE[p.id] || PROVIDER_GUIDANCE["custom-s3"];

      endpointInput.placeholder = p.endpointTemplate || "留空使用标准 AWS 区域端点";
      if (env.endpoint) {
        endpointRow.setHelp("由服务器环境变量托管（只读）。");
      } else if (p.id === "aws-s3" && endpointInput.value.trim()) {
        endpointRow.setHelp("标准 Amazon S3 建议留空此项。");
      } else {
        endpointRow.setHelp(guide.endpointHelp);
      }

      regionInput.placeholder = p.defaultRegion || "us-east-1";
      regionRow.setHelp(guide.regionHelp);

      bucketInput.placeholder = guide.bucketPlaceholder;
      if (env.bucket) {
        bucketRow.setHelp("由服务器环境变量托管（只读）。");
      } else {
        bucketRow.setHelp(guide.bucketHelp);
      }

      const matched = isMatchingPreset(p);
      advStatusBadge.className = matched ? "np-badge" : "np-badge np-badge--warning";
      advStatusBadge.textContent = matched ? `已按「${p.name}」预设` : "已自定义";
      advFoot.hidden = matched;
    }

    function applyProviderDefaults(presetId, updateRegion = true) {
      const p = presetsById.get(presetId);
      if (!p) return;
      if (updateRegion) regionInput.value = p.defaultRegion;
      pathStyleCheck.input.checked = Boolean(p.forcePathStyle);
      chunkCheck.input.checked = Boolean(p.useChunkEncoding);
      disablePayloadCheck.input.checked = Boolean(p.disablePayloadSigning);
      disableChecksumCheck.input.checked = Boolean(p.disableDefaultChecksumValidation);
      condPutCheck.input.checked = Boolean(p.supportsConditionalPut);
      aclSelect.value = p.defaultAcl;
      syncProviderHints();
    }

    providerSelect.addEventListener("change", () => {
      applyProviderDefaults(providerSelect.value, true);
      isDirty = true;
      saveBar.setDirty();
    });
    endpointInput.addEventListener("input", () => syncProviderHints());
    resetAdvBtn.addEventListener("click", () => {
      applyProviderDefaults(providerSelect.value, false);
      isDirty = true;
      saveBar.setDirty();
    });

    for (const ctrl of [
      pathStyleCheck.input,
      chunkCheck.input,
      disablePayloadCheck.input,
      disableChecksumCheck.input,
      condPutCheck.input,
      aclSelect,
    ]) {
      ctrl.addEventListener("change", () => syncProviderHints());
    }

    const advDetails = node("details", "np-box cm-adv-box");
    const advSummary = node("summary");
    advSummary.append(document.createTextNode("高级协议兼容参数"));
    const advEnd = node("span", "cm-adv-box__summary-end");
    const chev = node("span", "np-box__chev");
    chev.append(svgIcon("M4 6l4 4 4-4"));
    advEnd.append(advStatusBadge, chev);
    advSummary.append(advEnd);

    const advBody = node("div", "np-box__body cm-adv-box__body");
    const advFs = node("fieldset", "np-fieldset np-settings");
    advFs.disabled = !canManage;

    const compatList = node("div", "cm-choice-list");
    compatList.append(
      pathStyleCheck.wrap,
      chunkCheck.wrap,
      disablePayloadCheck.wrap,
      disableChecksumCheck.wrap,
      condPutCheck.wrap
    );
    advFs.append(
      controlRow("协议兼容选项", compatList).row,
      controlRow("对象访问权限（ACL）", aclSelect, "现代对象存储通常通过存储桶策略或 CDN 控制公开读，保持「不发送」兼容性最佳。").row
    );
    advBody.append(advFs, advFoot);
    advDetails.append(advSummary, advBody);

    const singleBucketAlertHost = node("div", "cm-stack cm-slot");
    function renderSingleBucketAlert() {
      singleBucketAlertHost.replaceChildren();
      if (state.hasCloudOnlyObjects) {
        const goRecallBtn = button("前往拉回本地", "", "button", "sm");
        goRecallBtn.addEventListener("click", () => navigate("overview", true));
        singleBucketAlertHost.append(
          inlineAlert(
            "当前存在仅云端对象，服务端点与存储桶已开启单桶保护。",
            "warning",
            "如需更换存储桶，请先前往「概览与同步」执行「云端拉回本地」；修改公开域名或新上传路径前缀可随时保存生效。",
            goRecallBtn
          )
        );
      }
    }
    renderSingleBucketAlert();

    const connBodyNodes = [singleBucketAlertHost];

    const connFs = node("fieldset", "np-fieldset np-settings");
    connFs.disabled = !canManage;
    connFs.append(
      enabledRow.row,
      providerRow.row,
      endpointRow.row,
      regionRow.row,
      bucketRow.row,
      accessKeyRow.row,
      secretRow.row,
      prefixRow.row
    );
    connBodyNodes.push(connFs, advDetails);

    const connCard = contentCard("存储连接配置", connBodyNodes, {
      headerBadges: [connStatusBadge],
      desc: "选择服务商后自动匹配协议参数。",
    });

    // 卡片 2: 公开交付与同步策略
    const publicBaseInput = node("input", "np-input cm-wide-input");
    publicBaseInput.id = "cm-public-base";
    publicBaseInput.value = state.publicBaseUrl || "";
    publicBaseInput.placeholder = "https://cdn.example.com";
    publicBaseInput.autocomplete = "off";
    publicBaseInput.disabled = !canManage || Boolean(env.publicBaseUrl);

    const knownBasesInput = node("textarea", "np-textarea cm-wide-input");
    knownBasesInput.id = "cm-known-bases";
    knownBasesInput.rows = 2;
    knownBasesInput.value = (state.knownBaseUrls || []).join("\n");
    knownBasesInput.placeholder = "每行一个历史公开域名，例如 https://old-cdn.example.com";
    knownBasesInput.disabled = !canManage;

    const cacheControlInput = node("input", "np-input cm-wide-input");
    cacheControlInput.id = "cm-cache-control";
    cacheControlInput.value = state.cacheControl || "";
    cacheControlInput.placeholder = "public, max-age=31536000, immutable";
    cacheControlInput.disabled = !canManage;

    const autoOffloadCheck = npCheck("cm-auto-offload", "新上传媒体自动同步上云", state.autoOffloadNewUploads, {
      disabled: !canManage,
    });
    const rewriteCheck = npCheck("cm-rewrite", "前台输出重写为公开域名", state.rewriteDeliveryUrls, {
      disabled: !canManage,
    });
    const keepLocalCheck = npCheck("cm-keep-local", "上传后保留本地副本", state.keepLocalCopy, {
      disabled: !canManage,
    });
    const deleteRemoteCheck = npCheck(
      "cm-delete-remote",
      "删除附件时同步删除云端文件（防误删默认关）",
      state.deleteRemoteOnMediaDelete,
      { disabled: !canManage }
    );

    const versioningCheck = npCheck("cm-versioning", "对象路径启用版本化", state.enableObjectVersioning, {
      disabled: !canManage,
      help: "为每次上传生成唯一版本段，防止图片编辑或同名替换受 CDN 旧缓存影响。",
    });
    const normalizeCheck = npCheck("cm-normalize", "保存文章时将云端地址规范化回站内路径", state.normalizeUrlsOnSave, {
      disabled: !canManage,
      help: "数据库保持站内相对路径，后续换 CDN 域名或停用插件零改库。",
    });
    const redirectCheck = npCheck("cm-redirect", "本地副本释放后，直连请求自动 302 跳转云端", state.redirectMissingLocal, {
      disabled: !canManage,
      help: "仅在本地文件不存在时生效，兜底旧外链与直连访问。",
    });
    const protectExternalCheck = npCheck(
      "cm-protect-external",
      "保护「云端桶导入」登记的外部原件",
      state.protectExternalObjectsOnDelete,
      {
        disabled: !canManage,
        help: "开启联动删除时，也不会误删从外部桶导入的原始文件。",
      }
    );
    const fallbackLocalCheck = npCheck("cm-fallback-local", "云端异常时自动降级写入本地", state.fallbackToLocalOnError, {
      disabled: !canManage,
      help: "默认关闭以便第一时间暴露配置错误；稳定运行的生产站可按需开启防网络抖动。",
    });

    const coreChoices = node("div", "cm-choice-list");
    coreChoices.append(autoOffloadCheck.wrap, rewriteCheck.wrap, keepLocalCheck.wrap, deleteRemoteCheck.wrap);

    const delivFs = node("fieldset", "np-fieldset np-settings");
    delivFs.disabled = !canManage;
    delivFs.append(
      controlRow(
        "公开访问域名",
        publicBaseInput,
        env.publicBaseUrl ? "由服务器环境变量托管（只读）。" : "对外交付媒体的 CDN 或自定义公开域名。",
        env.publicBaseUrl ? envBadge() : null
      ).row,
      controlRow("同步与交付策略", coreChoices).row
    );

    const delivAdvBadge = badge("默认推荐", "");
    const resetDelivAdvBtn = button("恢复推荐默认值", "link", "button", "xs");
    resetDelivAdvBtn.disabled = !canManage;
    const delivAdvFoot = node("div", "cm-adv-box__foot");
    delivAdvFoot.append(resetDelivAdvBtn);

    function isDeliveryAdvDefault() {
      return (
        versioningCheck.input.checked === true &&
        normalizeCheck.input.checked === true &&
        redirectCheck.input.checked === true &&
        protectExternalCheck.input.checked === true &&
        fallbackLocalCheck.input.checked === false
      );
    }

    function syncDeliveryAdvBadge() {
      const matched = isDeliveryAdvDefault();
      delivAdvBadge.className = matched ? "np-badge" : "np-badge np-badge--warning";
      delivAdvBadge.textContent = matched ? "默认推荐" : "已调整";
      delivAdvFoot.hidden = matched;
    }

    for (const ctrl of [
      versioningCheck.input,
      normalizeCheck.input,
      redirectCheck.input,
      protectExternalCheck.input,
      fallbackLocalCheck.input,
    ]) {
      ctrl.addEventListener("change", () => syncDeliveryAdvBadge());
    }

    resetDelivAdvBtn.addEventListener("click", () => {
      versioningCheck.input.checked = true;
      normalizeCheck.input.checked = true;
      redirectCheck.input.checked = true;
      protectExternalCheck.input.checked = true;
      fallbackLocalCheck.input.checked = false;
      syncDeliveryAdvBadge();
      isDirty = true;
      saveBar.setDirty();
    });

    const delivAdvDetails = node("details", "np-box cm-adv-box");
    const delivAdvSummary = node("summary");
    delivAdvSummary.append(document.createTextNode("高级交付与兜底选项"));
    const delivAdvEnd = node("span", "cm-adv-box__summary-end");
    const delivChev = node("span", "np-box__chev");
    delivChev.append(svgIcon("M4 6l4 4 4-4"));
    delivAdvEnd.append(delivAdvBadge, delivChev);
    delivAdvSummary.append(delivAdvEnd);

    const delivAdvBody = node("div", "np-box__body cm-adv-box__body");
    const delivAdvFs = node("fieldset", "np-fieldset np-settings");
    delivAdvFs.disabled = !canManage;

    const advDelivChoices = node("div", "cm-choice-list");
    advDelivChoices.append(
      versioningCheck.wrap,
      normalizeCheck.wrap,
      redirectCheck.wrap,
      protectExternalCheck.wrap,
      fallbackLocalCheck.wrap
    );

    delivAdvFs.append(
      controlRow("兜底与保护机制", advDelivChoices).row,
      controlRow("历史访问域名", knownBasesInput, "更换公开访问域名时会自动追加保留，再次保存文章时一并收编规范化。").row,
      controlRow("缓存控制（Cache-Control）", cacheControlInput, "写入云端对象元数据；开启版本化推荐使用 public, max-age=31536000, immutable。").row
    );
    delivAdvBody.append(delivAdvFs, delivAdvFoot);
    delivAdvDetails.append(delivAdvSummary, delivAdvBody);

    const delivCard = contentCard("公开交付与同步策略", [delivFs, delivAdvDetails], {
      desc: `仅接管 ${state.siteMediaPublicPath} 媒体文件，SVG 与站点字体默认本地直通。`,
    });

    function collectPayload() {
      const known = knownBasesInput.value
        .split(/\r?\n/)
        .map((x) => x.trim())
        .filter(Boolean);
      return {
        version: state.version,
        enabled: enabledRow.input.checked,
        provider: providerSelect.value,
        endpoint: endpointInput.value.trim(),
        region: regionInput.value.trim(),
        bucket: bucketInput.value.trim(),
        accessKeyId: accessKeyInput.value.trim(),
        secretAccessKey: secretInput.value.trim(),
        keyPrefix: prefixInput.value.trim(),
        publicBaseUrl: publicBaseInput.value.trim(),
        knownBaseUrls: known,
        forcePathStyle: pathStyleCheck.input.checked,
        useChunkEncoding: chunkCheck.input.checked,
        disablePayloadSigning: disablePayloadCheck.input.checked,
        disableDefaultChecksumValidation: disableChecksumCheck.input.checked,
        supportsConditionalPut: condPutCheck.input.checked,
        objectAcl: aclSelect.value,
        autoOffloadNewUploads: autoOffloadCheck.input.checked,
        keepLocalCopy: keepLocalCheck.input.checked,
        fallbackToLocalOnError: fallbackLocalCheck.input.checked,
        enableObjectVersioning: versioningCheck.input.checked,
        cacheControl: cacheControlInput.value.trim(),
        normalizeUrlsOnSave: normalizeCheck.input.checked,
        rewriteDeliveryUrls: rewriteCheck.input.checked,
        redirectMissingLocal: redirectCheck.input.checked,
        deleteRemoteOnMediaDelete: deleteRemoteCheck.input.checked,
        protectExternalObjectsOnDelete: protectExternalCheck.input.checked,
      };
    }

    const testBtn = button("测试连接与交付", "", "button");
    testBtn.disabled = !canManage;
    const saveBar = createSaveBar("保存设置", canManage, [testBtn]);

    form.addEventListener("input", () => {
      isDirty = true;
      saveBar.setDirty();
    });
    form.addEventListener("change", () => {
      isDirty = true;
      saveBar.setDirty();
    });

    function applyServerState(next) {
      state = next;
      enabledRow.input.checked = Boolean(next.enabled);
      providerSelect.value = next.provider || "";
      endpointInput.value = next.endpoint || "";
      regionInput.value = next.region || "";
      bucketInput.value = next.bucket || "";
      accessKeyInput.value = next.accessKeyId || "";
      secretInput.value = next.secretAccessKey || "";
      prefixInput.value = next.keyPrefix || "";
      pathStyleCheck.input.checked = Boolean(next.forcePathStyle);
      chunkCheck.input.checked = Boolean(next.useChunkEncoding);
      disablePayloadCheck.input.checked = Boolean(next.disablePayloadSigning);
      disableChecksumCheck.input.checked = Boolean(next.disableDefaultChecksumValidation);
      condPutCheck.input.checked = Boolean(next.supportsConditionalPut);
      aclSelect.value = next.objectAcl || "none";
      publicBaseInput.value = next.publicBaseUrl || "";
      knownBasesInput.value = (next.knownBaseUrls || []).join("\n");
      cacheControlInput.value = next.cacheControl || "";
      autoOffloadCheck.input.checked = Boolean(next.autoOffloadNewUploads);
      rewriteCheck.input.checked = Boolean(next.rewriteDeliveryUrls);
      keepLocalCheck.input.checked = Boolean(next.keepLocalCopy);
      deleteRemoteCheck.input.checked = Boolean(next.deleteRemoteOnMediaDelete);
      versioningCheck.input.checked = Boolean(next.enableObjectVersioning);
      normalizeCheck.input.checked = Boolean(next.normalizeUrlsOnSave);
      redirectCheck.input.checked = Boolean(next.redirectMissingLocal);
      protectExternalCheck.input.checked = Boolean(next.protectExternalObjectsOnDelete);
      fallbackLocalCheck.input.checked = Boolean(next.fallbackToLocalOnError);
      renderSingleBucketAlert();
      updateHeaderBadge();
      syncProviderHints();
      syncDeliveryAdvBadge();
    }

    refreshCleanState = async () => {
      const seq = ++loadSeq;
      const latest = await req("/settings");
      if (isDestroyed() || seq !== loadSeq || isDirty || saving) return;
      applyServerState(latest);
    };

    testBtn.addEventListener("click", async () => {
      clearNotice();
      testResultHost.replaceChildren();
      setButtonLoading(testBtn, true, "诊断中…");
      try {
        const res = await req("/connection/test", { method: "POST", body: collectPayload() });
        const statusTone = res.passed ? (res.hasWarnings ? "warning" : "success") : "danger";
        const statusLabel = res.passed ? (res.hasWarnings ? "通过（含提醒）" : "全部通过") : "未通过";

        const preview = node("div", "cm-sample-preview");
        preview.append(
          node("span", "cm-muted", "样例交付预览："),
          node("span", "cm-mono", `${res.sampleLocalPath} → ${res.samplePublicUrl}`)
        );

        const list = node("ul", "np-checklist cm-checklist");
        for (const s of res.steps || []) {
          const li = node("li", s.status === "pass" ? "is-done" : "");
          const mark = node("span", `np-checklist__mark cm-checklist__mark--${s.status}`);
          if (s.status === "pass") mark.append(svgIcon("M3 8.5l3.2 3.2L13 4.8"));
          else if (s.status === "warn") mark.append(svgIcon("M8 3.5v5.5M8 11.8v.4"));
          else mark.append(svgIcon("M4 4l8 8M12 4l-8 8"));
          const main = node("div", "cm-checklist__main");
          main.append(node("div", "cm-checklist__title", s.title), node("span", "np-checklist__sub", s.message));
          const time = node("span", "np-checklist__time", `${s.elapsedMs} ms`);
          li.append(mark, main, time);
          list.append(li);
        }

        const dismissBtn = button("收起", "ghost", "button", "xs");
        dismissBtn.addEventListener("click", () => testResultHost.replaceChildren());

        testResultHost.replaceChildren(
          contentCard("连通性与交付诊断", [preview, list], {
            headerBadges: [badge(statusLabel, statusTone)],
            actions: [dismissBtn],
          })
        );
        testResultHost.scrollIntoView?.({ behavior: "smooth", block: "nearest" });
      } catch (e) {
        showNotice(errorMessage(e), "danger");
      } finally {
        setButtonLoading(testBtn, false, "", !canManage);
      }
    });

    let saving = false;
    form.addEventListener("submit", async (e) => {
      e.preventDefault();
      if (saving) return;
      saving = true;
      clearNotice();
      saveBar.setSaving();
      connFs.disabled = true;
      advFs.disabled = true;
      delivFs.disabled = true;
      delivAdvFs.disabled = true;
      testBtn.disabled = true;
      try {
        const saved = await req("/settings", { method: "PUT", body: collectPayload() });
        isDirty = false;
        applyServerState(saved);
        onSettingsSaved?.(saved);
        saveBar.setSaved(`已保存于 ${formatTimeOnly(new Date(), locale)}`);
        showNotice("设置已保存并生效。", "success");
      } catch (err) {
        saveBar.setError("保存失败");
        showNotice(errorMessage(err), "danger");
      } finally {
        saving = false;
        connFs.disabled = !canManage;
        advFs.disabled = !canManage;
        delivFs.disabled = !canManage;
        delivAdvFs.disabled = !canManage;
        testBtn.disabled = !canManage;
      }
    });

    updateHeaderBadge();
    syncProviderHints();
    syncDeliveryAdvBadge();

    form.append(connCard, delivCard, saveBar.bar);
  }

  return { load };
}
