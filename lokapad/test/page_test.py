"""Drives the iPad page in a 1024x768 touch browser against the Firebase stand-in.
Screenshots go to ./shots for a look."""
import base64, glob, json, os, subprocess, sys, time, urllib.request
from playwright.sync_api import sync_playwright
ROOT=os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SHOTS=os.path.join(os.getcwd(),'shots'); os.makedirs(SHOTS, exist_ok=True)
ROOM='a'*32
fb=subprocess.Popen([sys.executable, ROOT+'/test/mock_firebase.py','9100'])
web=subprocess.Popen([sys.executable,'-m','http.server','8080','-d',ROOT],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
time.sleep(1)
def fput(path, val):
    r=urllib.request.Request('http://127.0.0.1:9100/'+path+'.json',data=json.dumps(val).encode(),method='PUT'); urllib.request.urlopen(r).read()
def fget(path):
    return json.loads(urllib.request.urlopen('http://127.0.0.1:9100/'+path+'.json').read())
fput('pair/ABCD2345',{'room':ROOM,'expires':9e15})
from PIL import Image as _I
import io as _io
_b=_io.BytesIO(); _src='/tmp/lp-wall.jpg'
_I.open(_src).save(_b,'JPEG') if os.path.exists(_src) else _I.new('RGB',(1366,768),(40,60,90)).save(_b,'JPEG')
fput('rooms/'+ROOM+'/w','data:image/jpeg;base64,'+base64.b64encode(_b.getvalue()).decode())
def _pic(rgb, glow):
    im=_I.new('RGB',(1366,768),rgb)
    from PIL import ImageDraw as _D
    d=_D.Draw(im); d.ellipse([583,180,783,380],fill=glow)
    b=_io.BytesIO(); im.save(b,'JPEG',quality=80); return 'data:image/jpeg;base64,'+base64.b64encode(b.getvalue()).decode()
fput('rooms/'+ROOM+'/lk/blue',_pic((8,14,26),(120,190,255)))
fput('rooms/'+ROOM+'/lk/led',_pic((14,10,6),(255,226,189)))
state={'vol':{'level':40,'muted':False},'mic':{'level':80,'muted':True},'bright':60,'media':{'title':'Blinding Lights','artist':'The Weeknd','app':'Spotify','playing':True},
 'stats':{'cpu':23,'ram':61,'gpu_temp':64,'gpu_load':30,'battery':88,'plugged':True},'ih':'','wh':'w1','lh':{'blue':'b1','led':'l1'},'apps':[{'n':'steam','label':'Steam'},{'n':'epic','label':'Epic Games'},{'n':'chrome','label':'Chrome'}],'mix':[{'p':'spotify','name':'Spotify','level':70,'muted':False},{'p':'cs2','name':'Counter-Strike 2','level':100,'muted':False},{'p':'system','name':'System sounds','level':40,'muted':True}],'lan':'http://192.168.1.7:8765/','n':1}
fput('rooms/'+ROOM+'/s',state)
errors=[]
try:
  with sync_playwright() as p:
    b=p.chromium.launch()
    ctx=b.new_context(viewport={'width':1024,'height':768},has_touch=True,is_mobile=True,device_scale_factor=1)
    pg=ctx.new_page(); pg.on('console',lambda m: m.type=='error' and errors.append(m.text)); pg.on('pageerror',lambda e: errors.append(str(e)))
    pg.goto('http://127.0.0.1:8080/index.html')
    pg.screenshot(path=SHOTS+'/1-pair.png')
    pg.fill('#db-input','127.0.0.1:9100'); pg.fill('#code-input','abcd 2345'); pg.click('#pair-go')
    time.sleep(3)
    assert fget('pair/ABCD2345') is None, 'pair not deleted'
    state['n']=2; fput('rooms/'+ROOM+'/s',state); time.sleep(2)
    st=pg.inner_text('#page-panel [data-status]'); print('status:', st); assert st=='Connected to the laptop', st
    pg.screenshot(path=SHOTS+'/2-panel.png')
    pg.tap('[data-volume=up]'); pg.tap('[data-app=steam]'); time.sleep(1.5)
    cmds=[ (v['a'], v.get('d') or v.get('n')) for k,v in sorted((fget('rooms/'+ROOM+'/c') or {}).items())]; print('cmds:', cmds)
    assert ('vol','up') in cmds and ('app','steam') in cmds, cmds
    fput('rooms/'+ROOM+'/c',None)
    # swipe right on empty space
    cdp=ctx.new_cdp_session(pg)
    def touch(kind, pts): cdp.send('Input.dispatchTouchEvent',{'type':kind,'touchPoints':pts})
    touch('touchStart',[{'x':520,'y':640}])
    for x in range(520,780,40): touch('touchMove',[{'x':x,'y':642}])
    touch('touchEnd',[]); time.sleep(0.6)
    pg.screenshot(path=SHOTS+'/3-keys.png')
    box=lambda sel: pg.locator(sel).bounding_box()
    w=box('[data-key=W]'); sp=box('[data-key=Space]')
    # hold W, press space while holding, release both
    touch('touchStart',[{'x':w['x']+20,'y':w['y']+20,'id':1}]); time.sleep(0.3)
    touch('touchStart',[{'x':w['x']+20,'y':w['y']+20,'id':1},{'x':sp['x']+40,'y':sp['y']+20,'id':2}]); time.sleep(0.2)
    pg.screenshot(path=SHOTS+'/4-keys-down.png')
    touch('touchEnd',[{'x':w['x']+20,'y':w['y']+20,'id':1}]); time.sleep(1.2)  # lifts W, Space stays down
    touch('touchEnd',[]); time.sleep(1)
    cmds=[(v['k'],v['s'],v['q']) for k,v in sorted((fget('rooms/'+ROOM+'/c') or {}).items())]
    print('keys:', cmds)
    seen=[(k,s_) for k,s_,q in cmds]
    assert seen[0]==('W',1) and ('Space',1) in seen and ('Space',0) in seen and ('W',0) in seen, seen
    assert seen.index(('W',0)) < seen.index(('Space',0)), seen
    # long press locks a key, a tap lets it go
    fput('rooms/'+ROOM+'/c',None)
    d=box('[data-key=D]')
    touch('touchStart',[{'x':d['x']+20,'y':d['y']+20,'id':3}]); time.sleep(0.9); touch('touchEnd',[{'x':d['x']+20,'y':d['y']+20,'id':3}]); time.sleep(1.3)
    assert 'is-latched' in pg.get_attribute('[data-key=D]','class'), 'long press did not lock D'
    pg.tap('[data-key=D]'); time.sleep(0.5)
    dl=[(v['k'],v['s']) for k,v in sorted((fget('rooms/'+ROOM+'/c') or {}).items())]; print('long press:', dl)
    assert dl[0]==('D',1) and dl[-1]==('D',0) and ('D',0) not in dl[:-1], dl
    # lock mode
    fput('rooms/'+ROOM+'/c',None)
    pg.tap('#lock-btn'); time.sleep(0.2)
    assert pg.inner_text('#lock-btn .sub')=='on', 'hold lock did not turn on'
    pg.tap('[data-key=W]'); time.sleep(0.4)
    pg.screenshot(path=SHOTS+'/5-lock.png')
    pg.tap('#release-btn'); time.sleep(0.8)
    pg.tap('#lock-btn'); time.sleep(0.2)
    assert pg.inner_text('#lock-btn .sub')=='off', 'hold lock did not turn off'
    lock=[(v['k'],v['s']) for k,v in sorted((fget('rooms/'+ROOM+'/c') or {}).items())]; print('lock:', lock)
    assert lock[0]==('W',1) and lock[-1]==('W',0), lock
    # look switch + portrait
    touch('touchStart',[{'x':700,'y':60}]); 
    for x in range(700,400,-50): touch('touchMove',[{'x':x,'y':62}])
    touch('touchEnd',[]); time.sleep(0.6)
    pg.tap('[data-look=led]'); time.sleep(0.6)
    assert 'look-led' in pg.get_attribute('body','class')
    assert ('look','led') in [(v['a'],v.get('v')) for v in (fget('rooms/'+ROOM+'/c') or {}).values()], 'look not sent to the laptop'
    assert len(pg.query_selector_all('#dock .app'))==3, 'dock should list the 3 installed apps'
    pg.screenshot(path=SHOTS+'/6-led.png')
    # swipe left to the sound-by-app page
    touch('touchStart',[{'x':600,'y':520}])
    for x in range(600,300,-50): touch('touchMove',[{'x':x,'y':522}])
    touch('touchEnd',[]); time.sleep(0.7)
    assert len(pg.query_selector_all('.mix-row'))==3, 'mixer rows'
    fput('rooms/'+ROOM+'/c',None)
    pg.tap('.mix-row:first-of-type .mix-mute') if False else pg.locator('.mix-row').first.locator('.mix-mute').tap()
    pg.locator('.mix-row').nth(1).locator('.step').first.tap(); time.sleep(0.8)
    mix=[(v['a'],v.get('p'),v.get('v')) for k,v in sorted((fget('rooms/'+ROOM+'/c') or {}).items())]; print('mix:', mix)
    assert ('appmute','spotify',None) in mix and ('appvol','cs2',95) in mix, mix
    pg.screenshot(path=SHOTS+'/6b-mixer.png')
    pg.click('[data-goto=panel]'); time.sleep(0.6)
    pg.set_viewport_size({'width':768,'height':1024}); time.sleep(0.5)
    pg.screenshot(path=SHOTS+'/7-portrait.png')
    touch('touchStart',[{'x':300,'y':990}]); 
    for x in range(300,600,50): touch('touchMove',[{'x':x,'y':992}])
    touch('touchEnd',[]); time.sleep(0.6)
    pg.screenshot(path=SHOTS+'/8-portrait-keys.png')
    # laptop goes quiet -> offline after 12 s
    pg.set_viewport_size({'width':1024,'height':768}); time.sleep(13.5)
    st=pg.inner_text('#page-panel [data-status]'); print('status later:', st); assert 'off' in st, st
    print('errors:', errors); assert not errors, errors
    b.close()
finally:
    fb.kill(); web.kill()
    if os.environ.get('SHOTS_TO_LOG'):  # artifacts aren't always reachable; the log always is
        for f in sorted(glob.glob(SHOTS+'/*.png')):
            from PIL import Image
            Image.open(f).convert('RGB').save(f[:-4]+'.jpg', quality=70)
            data=base64.b64encode(open(f[:-4]+'.jpg','rb').read()).decode()
            print('SHOT-BEGIN', os.path.basename(f))
            for i in range(0, len(data), 8000): print('SHOT', data[i:i+8000])
            print('SHOT-END')
