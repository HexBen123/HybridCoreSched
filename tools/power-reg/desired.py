# 电源设置的取值（调度器 2.8 起的策略，改这里后运行 gen.py 重新生成 PowerSettings/）：(目标, profile 或 None, 设置, 'AC'/'DC') -> 值
# SCHEDPOLICY / SHORTSCHEDPOLICY 的取值是可选值序号：0 全部，1 只用性能处理器，2 首选性能处理器，3 只用高能效处理器，4 首选高能效处理器，5 自动
SUB='54533251-82be-4824-96c1-47b60b740d00'
S={'SCHEDPOLICY':'93b8b6dc-0698-4d1c-9ee4-0644e900c85d','SHORTSCHEDPOLICY':'bae08b81-2d5e-4688-ad6a-13243356654b',
   'HETEROPOLICY':'7f2f5cfa-f10c-4823-b5e1-e93ae85f46b5','SMTUNPARKPOLICY':'b28a6829-c5f7-444e-8f61-10e24e85c532',
   'PERFAUTONOMOUS':'8baa4a8a-14c6-4451-8e8b-14bdbd197537','CPMINCORES':'0cc5b647-c1df-4637-891a-dec35c318583',
   'CPMINCORES1':'0cc5b647-c1df-4637-891a-dec35c318584'}
T={'Balanced':'381b4222-f694-41f0-9685-ff5bb260df2e',
   'OV_MAX':'ded574b5-45a0-4f42-8737-46345c09c238','OV_MIN':'961cc777-2547-4f9d-8174-7d86181b8a7a'}
P={'Medium':'a4a61b5f-f42c-4d23-b3ab-5c27df9f0f18','Low':'c04a802d-2205-4910-ae98-3b51e3bb72f2','Utility':'33cc3a0d-45ee-43ca-86c4-695bfc9a313b',
   'Eco':'336c7511-f109-4172-bb3a-3ea51f815ada','Media':'0c3d5326-944b-4aab-8ad8-fe422a0e50e0'}
# 不写“更好的性能”覆盖方案（3af9b8d9）：Windows 11 只有最佳能效、平衡、最佳性能三个电源模式，这个旧覆盖方案上有取值时
# 设置里的电源模式会变成“推荐 / 更好的性能 / 最佳性能”，最佳能效从列表里消失
MODE={'Balanced':'B','OV_MAX':'P','OV_MIN':'E'}
def desired():
    d={}
    for t,m in MODE.items():
        if m=='P': sched=[2,4,4,4,4,4]; hetero=0; allAc=100; pAc=100; pDc=None
        elif m=='E': sched=[4,4,4,4,3,4]; hetero=4; allAc=None; pAc=0; pDc=0
        else: sched=[5,4,4,4,4,4]; hetero=4; allAc=100; pAc=0; pDc=0
        for side in ('AC','DC'):
            d[(t,None,'SCHEDPOLICY',side)]=sched[0]; d[(t,None,'SHORTSCHEDPOLICY',side)]=sched[0]
            d[(t,None,'HETEROPOLICY',side)]=hetero; d[(t,None,'SMTUNPARKPOLICY',side)]=1; d[(t,None,'PERFAUTONOMOUS',side)]=1
            if side=='AC' and allAc is not None: d[(t,None,'CPMINCORES','AC')]=allAc
            pf=pAc if side=='AC' else pDc
            if pf is not None: d[(t,None,'CPMINCORES1',side)]=pf
            for i,p in enumerate(['Medium','Low','Utility','Eco','Media']):
                for s in ('SCHEDPOLICY','SHORTSCHEDPOLICY'): d[(t,p,s,side)]=sched[i+1]
    return d
