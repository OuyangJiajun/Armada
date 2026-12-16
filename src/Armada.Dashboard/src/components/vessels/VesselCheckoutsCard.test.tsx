import { fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { VesselCheckoutHost } from '../../types/models';
import VesselCheckoutsCard from './VesselCheckoutsCard';

const locale = { locale: 'en' };
vi.mock('../../context/LocaleContext', () => ({ useLocale: () => locale }));

const admiral: VesselCheckoutHost = {
  hostName: 'office', captainNames: ['A'], connected: true, source: 'Mapped',
  path: 'C:\\work\\repo', branch: 'feature', head: 'abcdef1234567890',
  remoteChecked: false, ready: true, canBind: true,
};
const harbor: VesselCheckoutHost = {
  ...admiral, harborId: 'hbr_1', captainNames: ['B', 'C'], path: null,
  source: 'Unbound', branch: null, head: null, ready: false,
};
const inspectUrl = '/api/v1/vessels/vsl_1/checkouts/inspect';
const fetchMock = vi.fn();
function reply(value: unknown, status = 200) {
  fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(value), { status }));
}
function report(hosts: VesselCheckoutHost[], canBind = true) {
  reply({ vesselId: 'vsl_1', defaultBranch: 'main', hosts, canBind });
}
function request(index: number, method: string, url: string, data: unknown) {
  expect(fetchMock).toHaveBeenNthCalledWith(index, url, expect.objectContaining({ method, body: JSON.stringify(data) }));
}

describe('VesselCheckoutsCard', () => {
  beforeEach(() => {
    locale.locale = 'en';
    vi.stubGlobal('fetch', fetchMock.mockReset());
  });
  afterEach(() => vi.unstubAllGlobals());

  it('only checks Git on demand and preserves readiness when the local branch differs', async () => {
    locale.locale = 'zh-Hans';
    report([admiral]);
    report([{ ...admiral, remoteChecked: true, remoteHead: '0123456789abcdef' }]);
    render(<VesselCheckoutsCard vesselId="vsl_1" />);
    expect(await screen.findByText('本地就绪')).toBeInTheDocument();
    expect(screen.getByText('未检查')).toBeInTheDocument();
    expect(screen.getByText('远端 main')).toBeInTheDocument();
    expect(screen.getByText('feature')).toBeInTheDocument();
    expect(fetchMock).toHaveBeenCalledTimes(1);
    request(1, 'POST', inspectUrl, { checkRemote: false });
    fireEvent.click(screen.getByRole('button', { name: '检查 Git 远端' }));
    expect(await screen.findByText('已就绪')).toBeInTheDocument();
    expect(screen.getByText('远端检查通过 1/1')).toBeInTheDocument();
    expect(screen.getByText(/主目录与远端版本不同/)).toBeInTheDocument();
    expect(screen.getByTitle(admiral.head!)).toHaveTextContent('abcdef1234');
    expect(screen.getByTitle('0123456789abcdef')).toHaveTextContent('0123456789');
    request(2, 'POST', inspectUrl, { checkRemote: true });
  });

  it('warns when different hosts read different commits from the remote', async () => {
    report([{ ...admiral, remoteChecked: true, remoteHead: '11111111' },
      { ...harbor, remoteChecked: true, remoteHead: '22222222', ready: true }]);
    render(<VesselCheckoutsCard vesselId="vsl_1" />);
    expect(await screen.findByText(/Remote commits differ/)).toBeInTheDocument();
  });

  it('distinguishes same-name hosts, validates paths, and refreshes after binding by Harbor ID', async () => {
    const mapped: VesselCheckoutHost = { ...harbor, path: 'D:\\work\\repo', source: 'Mapped', ready: true };
    report([admiral, harbor, { ...harbor, harborId: 'hbr_2', captainNames: ['D'] }]);
    reply(mapped);
    report([admiral, mapped]);
    render(<VesselCheckoutsCard vesselId="vsl_1" />);
    const target = within(await screen.findByRole('article', { name: 'office · hbr_1' }));
    expect(target.getByText('B · C')).toBeInTheDocument();
    expect(screen.getByRole('article', { name: 'office · hbr_2' })).toHaveTextContent('D');
    fireEvent.click(target.getByText('Bind directory'));
    const input = target.getByRole('textbox');
    const save = target.getByText('Save binding');
    expect(save).toBeDisabled();
    fireEvent.change(input, { target: { value: 'D:relative' } });
    fireEvent.click(save);
    expect(target.getByRole('alert')).toHaveTextContent('absolute project path');
    expect(fetchMock).toHaveBeenCalledTimes(1);
    fireEvent.change(input, { target: { value: ' ' + mapped.path + ' ' } });
    fireEvent.click(save);
    expect(await screen.findByText(mapped.path!)).toBeInTheDocument();
    request(2, 'PUT', '/api/v1/vessels/vsl_1/checkouts', { harborId: 'hbr_1', path: mapped.path });
    request(3, 'POST', inspectUrl, { checkRemote: false });
  });

  it('binds the Admiral with a null ID and preserves the edit after a conflict', async () => {
    report([admiral]);
    reply({ Message: 'Repository mismatch' }, 409);
    render(<VesselCheckoutsCard vesselId="vsl_1" />);
    fireEvent.click(await screen.findByText('Change directory'));
    fireEvent.change(screen.getByRole('textbox'), { target: { value: '/src/repo' } });
    fireEvent.click(screen.getByText('Save binding'));
    expect(await screen.findByRole('alert')).toHaveTextContent('Repository mismatch');
    request(2, 'PUT', '/api/v1/vessels/vsl_1/checkouts', { harborId: null, path: '/src/repo' });
    expect(screen.getByRole('textbox')).toHaveValue('/src/repo');
    fireEvent.click(screen.getByText('Cancel'));
    expect(screen.getByText(admiral.path!)).toBeInTheDocument();
  });

  it('supports retry and respects both binding permissions and host connectivity', async () => {
    reply({ message: 'Service unavailable' }, 503);
    report([admiral, harbor], false);
    report([{ ...admiral, canBind: false }, { ...harbor, connected: false, source: 'Offline', message: 'Disconnected' }]);
    render(<VesselCheckoutsCard vesselId="vsl_1" />);
    expect(await screen.findByRole('alert')).toHaveTextContent('Service unavailable');
    fireEvent.click(screen.getByText('Refresh directories'));
    expect(await screen.findByText('Bound')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /directory/i })).not.toBeInTheDocument();
    fireEvent.click(screen.getByText('Refresh directories'));
    expect(await screen.findByText('Disconnected')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /directory/i })).not.toBeInTheDocument();
  });
});
