@echo off
cd /d "%~dp0"
title 停止扣扣米提示词收集器
python -c "import urllib.request,json,os;pf=next((x for x in ('data/内部缓存/.port','data/.port') if os.path.exists(x)),None);p=int(open(pf,encoding='utf-8').read().strip()) if pf else (json.load(open('data/设置.json',encoding='utf-8')).get('port',8765) if os.path.exists('data/设置.json') else 8765);op=urllib.request.build_opener(urllib.request.ProxyHandler({}));op.open(urllib.request.Request(f'http://127.0.0.1:{p}/api/quit',data=b'{}',headers={'Content-Type':'application/json'}),timeout=5);print('已停止扣扣米提示词收集器。')" 2>nul || echo 扣扣米提示词收集器本来就没在运行。
ping -n 4 127.0.0.1 >nul
