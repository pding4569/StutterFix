"""Run only our build process tree while ADOFAI is absent; restart if it starts."""
import ctypes
from ctypes import wintypes
import os
import subprocess
import sys
import threading
import time

class Process(ctypes.Structure):
    _fields_=[('size',wintypes.DWORD),('usage',wintypes.DWORD),('pid',wintypes.DWORD),
              ('heap',ctypes.c_size_t),('module',wintypes.DWORD),('threads',wintypes.DWORD),
              ('parent',wintypes.DWORD),('priority',wintypes.LONG),('flags',wintypes.DWORD),
              ('name',wintypes.WCHAR*260)]
k=ctypes.WinDLL('kernel32',use_last_error=True)
k.CreateToolhelp32Snapshot.restype=wintypes.HANDLE
k.CreateToolhelp32Snapshot.argtypes=[wintypes.DWORD,wintypes.DWORD]
k.Process32FirstW.argtypes=[wintypes.HANDLE,ctypes.POINTER(Process)]
k.Process32NextW.argtypes=[wintypes.HANDLE,ctypes.POINTER(Process)]
k.CloseHandle.argtypes=[wintypes.HANDLE]

def game():
    snap=k.CreateToolhelp32Snapshot(2,0)
    if snap==ctypes.c_void_p(-1).value:
        return True  # Process inventory unavailable: wait.
    try:
        p=Process(); p.size=ctypes.sizeof(p)
        ok=k.Process32FirstW(snap,ctypes.byref(p))
        while ok:
            if p.name.lower()=='a dance of fire and ice.exe':
                return True
            ok=k.Process32NextW(snap,ctypes.byref(p))
        return False
    finally:
        k.CloseHandle(snap)

def run(command):
    if command and command[0]=='--':
        command=command[1:]
    if not command:
        return 1
    while True:
        while game():
            print('Game active: waiting 60 seconds before building.',flush=True)
            time.sleep(60)
        child=subprocess.Popen(command,shell=command[0].lower().endswith(('.bat','.cmd')),
                               creationflags=subprocess.CREATE_NO_WINDOW,
                               stdout=subprocess.PIPE,stderr=subprocess.STDOUT)
        # PowerShell에서 숨긴 자식의 표준 핸들은 그대로 상속되지 않을 수 있다.
        # 명시적으로 읽고 전달해 빌드/패키지 검사 근거가 비지 않게 한다.
        def forward():
            for line in iter(child.stdout.readline,b''):
                sys.stdout.buffer.write(line)
                sys.stdout.buffer.flush()
        output=threading.Thread(target=forward,daemon=True)
        output.start()
        interrupted=False
        while child.poll() is None:
            if game():
                print('Game started: stopping only this build process tree; retrying after game exit.',flush=True)
                subprocess.run(['taskkill.exe','/PID',str(child.pid),'/T','/F'],
                               stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,
                               creationflags=subprocess.CREATE_NO_WINDOW,check=False)
                child.wait(); interrupted=True
                break
            time.sleep(.1)
        output.join()
        child.stdout.close()
        if not interrupted:
            return child.returncode

if __name__=='__main__':
    sys.exit(run(sys.argv[1:]))
