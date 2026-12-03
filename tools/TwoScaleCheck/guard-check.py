"""CPU-only check: injected game state; never starts the game or a GPU workload."""
import importlib.util
from pathlib import Path
import subprocess
import sys
import tempfile

spec=importlib.util.spec_from_file_location('idle_build',Path(__file__).with_name('idle-build.py'))
guard=importlib.util.module_from_spec(spec); spec.loader.exec_module(guard)
real_popen=subprocess.Popen
children=[]
sleeps=[]
first_probe=True
unrelated=real_popen([sys.executable,'-c','import time; time.sleep(30)'],creationflags=subprocess.CREATE_NO_WINDOW)
try:
    with tempfile.TemporaryDirectory(prefix='two scale guard ',dir=sys.argv[1]) as folder:
        helper=Path(folder)/'build helper.py'
        helper.write_text('import time\nfrom pathlib import Path\ntime.sleep(.3)\nPath(__file__).with_suffix(".done").write_text("ok")\n',encoding='utf-8')
        def popen(command,*args,**kwargs):
            p=real_popen(command,*args,**kwargs)
            if len(command)>1 and command[1]==str(helper):
                children.append(p)
            return p
        def simulated_game():
            global first_probe
            if first_probe:
                first_probe=False
                return True
            return len(children)==1 and children[0].poll() is None
        guard.subprocess.Popen=popen
        guard.game=simulated_game
        # Keep real short polling; substitute only the one-minute idle wait.
        real_sleep=guard.time.sleep
        def sleep(seconds):
            if seconds==60:
                sleeps.append(seconds)
            else:
                real_sleep(seconds)
        guard.time.sleep=sleep
        result=guard.run([sys.executable,str(helper)])
        assert result==0 and len(children)==2 and sleeps==[60]
        assert children[0].returncode!=0 and children[1].returncode==0
        assert helper.with_suffix('.done').read_text()=='ok'
        assert unrelated.poll() is None, 'Unrelated process was stopped'
        print('PASS build guard initial wait/owned-tree stop/retry/paths with spaces/unrelated process preserved')
finally:
    guard.subprocess.Popen=real_popen
    unrelated.terminate(); unrelated.wait()
