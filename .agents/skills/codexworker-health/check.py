import json
import os
import sys
import urllib.error
import urllib.request

url = os.environ['CODEXWORKER_HEALTH_URL']
path = os.environ['CODEXWORKER_RESULT_PATH']
try:
    with urllib.request.urlopen(url, timeout=15) as response:
        status, body = response.status, response.read(8192).decode('utf-8', errors='replace')
except urllib.error.HTTPError as error:
    status, body = error.code, error.read(8192).decode('utf-8', errors='replace')
except (urllib.error.URLError, TimeoutError) as error:
    status, body = 0, str(error)
result = {'statusCode': status, 'body': body}
with open(path, 'w', encoding='utf-8') as result_file:
    json.dump(result, result_file)
print(json.dumps(result))
sys.exit(0 if 200 <= status < 300 else 1)
