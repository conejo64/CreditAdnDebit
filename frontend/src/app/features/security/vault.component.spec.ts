import { HttpClientTestingModule, HttpTestingController } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { environment } from '../../../environments/environment';
import { NotificationService } from '../../core/notification.service';
import { VaultComponent } from './vault.component';

const EMPTY_MESSAGE = 'No hay accesos a la bóveda registrados.';
const FAILED_MESSAGE = 'No se pudo cargar la auditoría de la bóveda.';

describe('VaultComponent — vault access audit', () => {
  let fixture: ComponentFixture<VaultComponent>;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [VaultComponent, HttpClientTestingModule],
      providers: [
        { provide: NotificationService, useValue: jasmine.createSpyObj('NotificationService', ['success', 'error', 'warning']) }
      ]
    });
    fixture = TestBed.createComponent(VaultComponent);
    http = TestBed.inject(HttpTestingController);
    http.expectOne(`${environment.apiUrl}/vault/active-key`).flush({ activeKeyId: 'k1', availableKeyIds: ['k1'] });
  });

  afterEach(() => http.verify());

  const auditRequest = () => http.expectOne(r => r.url.startsWith(`${environment.apiUrl}/audit/latest`));
  const event = (eventType: string, payload: unknown) => ({
    id: eventType, service: 'CardVault', eventType, occurredOn: '2026-12-30T18:00:00Z',
    payloadJson: typeof payload === 'string' ? payload : JSON.stringify(payload)
  });
  const show = (events: unknown[]) => {
    auditRequest().flush(events);
    fixture.detectChanges();
  };
  const table = (): string => fixture.nativeElement.querySelector('table').innerText;

  it('asks the server only for vault events', () => {
    const req = auditRequest();
    expect(req.request.params.get('eventTypePrefix')).toBe('vault.');
    req.flush([]);
  });

  it('shows who read which card', () => {
    show([event('vault.detokenize', { token: 'tok_abc', maskedPan: '411111******1111', keyId: 'k1', actor: 'ana@test.local' })]);

    expect(table()).toContain('ana@test.local');
    expect(table()).toContain('vault.detokenize');
    expect(table()).toContain('411111******1111');
    expect(table()).not.toContain(EMPTY_MESSAGE);
  });

  it('shows the key of a rotation and the size of a re-encryption batch', () => {
    show([
      event('vault.key.rotated', { keyId: 'k2', actor: 'ana@test.local' }),
      event('vault.reencrypt.batch', { recordsAffected: 7, keyId: 'k2', actor: 'system' })
    ]);

    expect(table()).toContain('k2');
    expect(table()).toContain('7');
  });

  it('keeps listing events when one payload is unreadable', () => {
    show([event('vault.detokenize', 'not json'), event('vault.tokenize', { actor: 'ana@test.local' })]);

    expect(fixture.nativeElement.querySelectorAll('tbody tr').length).toBe(2);
  });

  it('says there are no accesses when the log is empty', () => {
    show([]);

    expect(table()).toContain(EMPTY_MESSAGE);
  });

  it('does not claim there are no accesses when the request fails', () => {
    auditRequest().flush('', { status: 500, statusText: 'Server Error' });
    fixture.detectChanges();

    expect(table()).toContain(FAILED_MESSAGE);
    expect(table()).not.toContain(EMPTY_MESSAGE);

    fixture.componentInstance.loadData();
    fixture.detectChanges();
    expect(table()).withContext('while the retry is pending').not.toContain(EMPTY_MESSAGE);
    http.expectOne(`${environment.apiUrl}/vault/active-key`).flush({ activeKeyId: 'k1', availableKeyIds: ['k1'] });
    show([]);
    expect(table()).toContain(EMPTY_MESSAGE);
  });
});
