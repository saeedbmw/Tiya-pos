from pathlib import Path
import json, sys, xml.etree.ElementTree as ET
root=Path(__file__).resolve().parents[1]
p=json.loads((root/'config/v1.profile.json').read_text(encoding='utf-8'))
app=(root/'src/TiyaPos.Desktop/App.xaml.cs').read_text(encoding='utf-8')
api=(root/'src/TiyaPos.ManagerApi/Program.cs').read_text(encoding='utf-8')
pwa=(root/'src/TiyaPos.ManagerApi/wwwroot/app.js').read_text(encoding='utf-8')
feature=(root/'src/TiyaPos.Desktop/Configuration/FeatureProfile.cs').read_text(encoding='utf-8')
proj=ET.parse(root/'src/TiyaPos.Desktop/TiyaPos.Desktop.csproj').getroot()
checks={
 'profile schema version is supported':p['schemaVersion']==1,
 'single manager, seller, warehouse and branch profile':p['deployment']=={'managerCount':1,'sellerCount':1,'warehouseCount':1,'branchCount':1,'offlineFirst':True},
 'all essential core modules remain enabled':all(p['coreModules'].get(k) is True for k in ['sales','returnsAndExchanges','productsAndVariants','barcodes','purchasesAndBasicSupplier','singleWarehouseInventory','basicCustomersAndDebt','basicFinancialReports','backupAndRestore','recoveryCache','auditLog','roleSeparation','woocommerceCoreSync','offlineSales']),
 'exactly selected retained capabilities are included':{k for k,v in p['includedV1Capabilities'].items() if v}=={'multiplePaymentMethods','automaticMessengerReports'},
 'all deferred modules are disabled in v1':all(v is False for v in p['optionalModules'].values()) and len(p['optionalModules'])==28,
 'remote power-on is hard-disabled':p['hardDisabledCapabilities'].get('wakeOnLan') is True and p['hardDisabledCapabilities'].get('remotePowerOn') is True,
 'future extensibility commitments are present':all(p['extensibility'].get(k) is True for k in ['featureFlags','versionedConfiguration','additiveDatabaseMigrations','providerAdapters','apiVersioning','futureModulesMustNotRequireCoreRewrite']),
 'desktop loads and validates the feature profile at startup':'Features = FeatureProfile.Load();' in app and 'Validate(profile);' in feature,
 'profile JSON is copied to desktop output':any(x.attrib.get('Link')=='config\\v1.profile.json' for x in proj.iter()),
 'startup validation fails closed on missing profile':'throw new InvalidOperationException' in feature,
 'stage 49 profile label is wired in main window':'ProfileLabel.Text' in (root/'src/TiyaPos.Desktop/MainWindow.xaml.cs').read_text(encoding='utf-8'),
 'remote relay ticket endpoint is disabled unless explicitly enabled':'if (!v1RemoteAccessEnabled) return Results.Problem' in api,
 'Passkey ceremonies require both v1 and WebAuthn enable flags':'v1PasskeyEnabled && string.Equals(Environment.GetEnvironmentVariable("TIYA_WEBAUTHN_ENABLED")' in api,
 'Passkey list and revoke endpoints are disabled in v1':'مدیریت Passkey در پروفایل نسخه اول فعال نیست.' in api,
 'PWA hides remote and Passkey panels when profile disables them':'relayPanel.hidden=!profile.remoteAccessEnabled' in pwa and 'passkeyPanel.hidden=!profile.passkeysEnabled' in pwa,
 'PWA defaults optional panels to hidden if feature config cannot load':'if(relayPanel)relayPanel.hidden=true' in pwa and 'if(passkeyPanel)passkeyPanel.hidden=true' in pwa,
}
for name,ok in checks.items(): print(('PASS' if ok else 'FAIL')+' - '+name)
print(f'RESULT: {sum(checks.values())}/{len(checks)} passed')
if not all(checks.values()): sys.exit(1)
