#!/usr/bin/env python3
"""Validate the desktop measurement plan and summarize only complete, consistent runs."""
import argparse
from collections import defaultdict
import csv
import json
import math
from pathlib import Path
import statistics


COUNTS = {'Scroll': 58, 'Zoom': 10, 'Select': 24, 'DeepScroll': 12}
METRICS = {'Dispatcher': 'dispatcherMs', 'Frame': 'frameMs'}
FRACTIONS = (.25, .85, .48, .96, .10, .65, .995, .33, 1, .72, .92, .985)
MEMORY = ('pssKiB', 'rssBytes', 'managedBytes', 'cacheEntries', 'cacheBytes', 'realizedTiles', 'allocatedBytes')


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read_tsv(path):
    with path.open(encoding='utf-8', newline='') as stream:
        return list(csv.DictReader(stream, delimiter='\t'))


def write_tsv(path, fields, rows):
    with path.open('w', encoding='utf-8', newline='') as stream:
        writer = csv.writer(stream, delimiter='\t', lineterminator='\n')
        writer.writerow(fields)
        writer.writerows(rows)


def number(value):
    return type(value) in (float, int) and math.isfinite(value)


def statistics_for(values):
    ordered = sorted(values)
    return statistics.median(ordered), ordered[math.ceil(.95 * len(ordered)) - 1], ordered[-1]


def expected_blocks(order):
    for mode in order:
        for phase in (mode, mode + '-warm'):
            for action in ('Scroll', 'Zoom', 'Select'):
                yield phase, action
        if len(order) == 2:
            yield mode + '-deep', 'DeepScroll'


def validate_view(mode, state):
    shelf = mode.startswith('3D')
    require(state['transitionSettled'] is True and all(state[key] is shelf for key in ('modelShelf', 'gridShelf', 'shelfActive')),
            f'{mode}: wrong mode or unfinished transition')
    require(state['realized'] >= state['visible'] > 0 and state['firstVisible'] and
            sum(state['fronts'].values()) == state['visible'], f'{mode}: incomplete realized viewport')
    if shelf:
        require(state['originals'] + state['models'] == state['visible'], f'{mode}: incomplete shelf representation')
    else:
        require(state['originals'] == state['models'] == 0, f'{mode}: visible shelf representation')


def validate_step(mode, action, step, index, previous):
    prefix = f'{mode}/{action}/{index}'
    require(step['action'] == action and step['index'] == index and step['matches'] is True and step['visibleMediaId'],
            f'{prefix}: missing or failed action')
    require(type(step['effective']) is bool, f'{prefix}: missing effect marker')
    raw, frame = step['dispatcherMs'], step['frameMs']
    require(number(raw) and number(frame) and 0 <= raw <= frame < 4000, f'{prefix}: invalid timing or timeout')
    target, actual, before = (step[key] for key in ('target', 'actual', 'before'))
    if action in ('Scroll', 'DeepScroll'):
        extent, after_extent = step['maxOffset'], step['actualMaxOffset']
        require(all(number(value) and value >= 0 for value in (target, actual, before, extent, after_extent)),
                f'{prefix}: missing scroll offset')
        require(step['effective'] == (abs(actual - before) > .5), f'{prefix}: inaccurate effect marker')
        if action == 'Scroll':
            require(target == index % 24 * 57 and abs(actual - min(target, extent)) <= 2,
                    f'{prefix}: historical target differs or was missed')
        else:
            require(extent > 1440 and abs(after_extent - extent) <= 2 and step['effective'] and
                    step['fraction'] == FRACTIONS[index] and abs(target - extent * FRACTIONS[index]) <= .01 and
                    abs(actual - target) <= 2 and (previous is None or step['visibleMediaId'] != previous['visibleMediaId']),
                    f'{prefix}: deep target, extent or realized viewport differs')
    elif action == 'Zoom':
        require(target == (240 if index % 2 == 0 else 250) and actual == target and step['effective'] == (actual != before),
                f'{prefix}: wrong zoom')
    else:
        require(isinstance(target, str) and target and target == actual and step['effective'] == (actual != before),
                f'{prefix}: wrong selection')


def validate(plan, raw):
    require(raw['schema'] == 3 and not raw['error'], raw.get('error') or 'invalid probe schema')
    require(raw['kind'] == plan['kind'] and raw['stock'] == plan['stock'] and raw['count'] == int(plan['count']) and
            raw['order'] == plan['order'].split(',') and raw['renderScaling'] == 1 and 'Wayland' in raw['backend'],
            'source, display or library metadata does not match the plan')
    if plan['kind'] == 'control':
        require(not raw['measurements'], 'control process reported timing blocks')
        for mode in raw['order']:
            validate_view(mode, raw['controls'][mode])
        return
    blocks = raw['measurements']
    require([(block['mode'], block['action']) for block in blocks] == list(expected_blocks(raw['order'])),
            'missing, extra or unordered blocks')
    for block in blocks:
        mode, action, steps = block['mode'], block['action'], block['steps']
        validate_view(mode, block['before'])
        require(len(steps) == COUNTS[action], f'{mode}/{action}: missing steps')
        for index, step in enumerate(steps):
            validate_step(mode, action, step, index, steps[index - 1] if index else None)
        if plan['kind'] == 'memory':
            sample = block['memory']
            require(all(number(sample[key]) and sample[key] >= 0 for key in MEMORY) and
                    sample['pssKiB'] > 0 and sample['rssBytes'] > 0 and sample['realizedTiles'] > 0,
                    f'{mode}/{action}: invalid memory sample')
        else:
            require(block['memory'] is None, f'{mode}/{action}: memory diagnosis enabled in timing run')
    if plan['stock'] == 'mixed' and '3D' in raw['order']:
        states = [block['before'] for block in blocks if block['mode'].startswith('3D')]
        require(all(any(state[key] > 0 for state in states) for key in ('originals', 'models', 'spines')) and
                any(state['fronts'].get('Title', 0) + state['fronts'].get('Logo', 0) > 0 for state in states),
                'mixed run did not visibly exercise original boxes, models, spine images and substitute covers')


def confirm_matrix(plan):
    sizes = {row['count'] for row in plan}
    for count in sizes:
        for stock in ('standard', 'mixed'):
            rows = [row for row in plan if row['count'] == count and row['stock'] == stock]
            timing = [row for row in rows if row['kind'] == 'timing']
            require({row['repeat'] for row in timing} == {'1', '2', '3'} and len(timing) == 3 and
                    {row['order'] for row in timing} == {'2D,3D', '3D,2D'} and
                    sorted(row['kind'] for row in rows) == ['control', 'memory', 'timing', 'timing', 'timing'],
                    f'incomplete matrix for {stock}/{count}')


def validate_images(folder, plan):
    from PIL import Image
    names = plan['order'].split(',')
    if plan['stock'] == 'mixed' and '3D' in names:
        names.append('3D-back')
    for mode in names:
        for suffix in ('.png', '-KWin.png'):
            with Image.open(folder / (mode + suffix)) as image:
                require(image.size == (2560, 1440) and any(low != high for low, high in image.convert('RGB').getextrema()),
                        f'invalid image {mode + suffix}')


def analyze(root):
    plan, statuses = (read_tsv(root / file) for file in ('plan.tsv', 'processes.tsv'))
    codes = {entry['directory']: entry['exitcode'] for entry in statuses}
    require(len(codes) == len(statuses) and len({row['directory'] for row in plan}) == len(plan) and plan,
            'empty plan or duplicate process directories')
    require(set(codes).issubset({row['directory'] for row in plan}), 'unplanned process')
    if (root / 'series.txt').read_text().strip() == 'matrix':
        confirm_matrix(plan)
    samples, per_run, deep, memory, checks, errors = [], [], [], [], [], []
    p95s = defaultdict(list)
    seen_pids = set()
    plan_keys = ('kind', 'stock', 'count', 'repeat', 'order', 'directory')
    for row in plan:
        directory = row['directory']
        folder = root / directory
        key = tuple(row[name] for name in plan_keys)
        try:
            require(codes.get(directory) == '0', f'process exit {codes.get(directory, "missing")}')
            raw = json.loads((folder / 'timings.json').read_text())
            validate(row, raw)
            require(raw['pid'] not in seen_pids, 'reused process PID within the series')
            seen_pids.add(raw['pid'])
            fixture = json.loads((folder / 'fixture.json').read_text())
            require(fixture['count'] == raw['count'] and fixture['stock'] == raw['stock'], 'fixture manifest differs')
            if row['kind'] == 'control':
                validate_images(folder, row)
        except (ValueError, KeyError, TypeError, OSError) as exc:
            errors.append((directory, str(exc).replace('\n', ' ')))
            continue
        for block in raw['measurements']:
            mode, action, steps, viewport = (block[name] for name in ('mode', 'action', 'steps', 'before'))
            base = (*key, mode, action)
            checks.append((*base, viewport['visible'], viewport['realized'], viewport['originals'], viewport['models'],
                           viewport['spines'], viewport['spineLogos'], json.dumps(viewport['fronts'], sort_keys=True), viewport['firstVisible']))
            if row['kind'] == 'memory':
                memory.append((*base, *(block['memory'][name] for name in MEMORY)))
                continue
            for step in steps:
                classification = {0: 'start', 24: 'return', 48: 'return'}.get(step['index'], 'other') if action == 'Scroll' else ''
                entry = (*base, classification, *(step[name] for name in (
                    'index', 'target', 'before', 'actual', 'effective', 'matches', 'visibleMediaId', 'fraction',
                    'maxOffset', 'actualMaxOffset', 'dispatcherMs', 'frameMs')))
                samples.append(entry)
                if action == 'DeepScroll':
                    deep.append((*entry, step['dispatcherMs'] == max(s['dispatcherMs'] for s in steps),
                                 step['frameMs'] == max(s['frameMs'] for s in steps)))
            groups = [('all', steps)]
            if action == 'Scroll':
                groups.extend((f'index-{index}', [steps[index]]) for index in (0, 24, 48))
            for group, group_steps in groups:
                for name, field in METRICS.items():
                    median, p95, maximum = statistics_for([step[field] for step in group_steps])
                    per_run.append((*base, group, name, len(group_steps), median, p95, maximum))
                    p95s[(row['stock'], int(row['count']), mode, action, group, name)].append(p95)
    fields = (*plan_keys, 'mode', 'action')
    sample_fields = (*fields, 'classification', 'index', 'target', 'before', 'actual', 'effective', 'matches',
                     'visibleMediaId', 'fraction', 'maxOffset', 'actualMaxOffset', 'dispatcherMs', 'frameMs')
    write_tsv(root / 'Einzelwerte.tsv', sample_fields, samples)
    write_tsv(root / 'TiefeSpruenge.tsv', (*sample_fields, 'slowestDispatcher', 'slowestFrame'), deep)
    write_tsv(root / 'Laufstatistik.tsv', (*fields, 'group', 'metric', 'n', 'medianMs', 'p95Ms', 'maxMs'), per_run)
    write_tsv(root / 'Speicher.tsv', (*fields, *MEMORY), memory)
    write_tsv(root / 'Sichtpruefung.tsv', (*fields, 'visible', 'realized', 'originals', 'models', 'spines', 'spineLogos',
                                           'fronts', 'firstVisible'), checks)
    write_tsv(root / 'Wiederholungen.tsv', ('stock', 'count', 'mode', 'action', 'group', 'metric', 'n', 'medianP95Ms',
                                           'minP95Ms', 'maxP95Ms', 'rangeMs', 'sampleStdDevMs'),
              [(*key, len(values), statistics.median(values), min(values), max(values), max(values) - min(values),
                statistics.stdev(values) if len(values) > 1 else '') for key, values in sorted(p95s.items())])
    write_tsv(root / 'Ungueltig.tsv', ('directory', 'reason'), errors)
    print(f'{len(plan) - len(errors)}/{len(plan)} valid processes, {len(samples)} timing samples, {len(memory)} memory blocks')
    for name, error in errors:
        print(f'Invalid {name}: {error}')
    return 1 if errors else 0


def self_test():
    assert statistics_for(range(1, 21)) == (10.5, 19, 20)
    assert statistics_for(range(1, 13)) == (6.5, 12, 12)
    step = dict(action='DeepScroll', index=0, matches=True, visibleMediaId='test', dispatcherMs=2., frameMs=5.,
                target=500., actual=500., before=0., effective=True, fraction=.25, maxOffset=2000., actualMaxOffset=2000.)
    validate_step('3D-deep', 'DeepScroll', step, 0, None)
    for invalid in (dict(step, actual=400), dict(step, frameMs=math.nan), dict(step, effective=False)):
        try:
            validate_step('3D-deep', 'DeepScroll', invalid, 0, None)
        except ValueError:
            continue
        raise AssertionError('invalid step accepted')
    print('Known percentile values and intentionally invalid steps verified.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('run', type=Path, nargs='?')
    parser.add_argument('--self-test', action='store_true')
    args = parser.parse_args()
    if args.self_test:
        self_test()
    elif args.run:
        raise SystemExit(analyze(args.run))
    else:
        parser.error('specify a run directory or --self-test')
