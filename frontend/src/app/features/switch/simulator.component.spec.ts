import { ComponentFixture, TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { SimulatorComponent } from './simulator.component';
import { SwitchService } from './switch.service';
import { CardService } from '../issuer/cards/card.service';
import { CustomerService } from '../issuer/customers/customer.service';
import { NotificationService } from '../../core/notification.service';
import { CommercialGovernanceService } from '../../core/commercial-governance.service';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const card = { id: 'card-1', accountId: 'acc-1', bin: '411111', panToken: 'tok_own_card', maskedPan: '411111******1111' };

describe('SimulatorComponent with own cards', () => {
  let fixture: ComponentFixture<SimulatorComponent>;
  let component: SimulatorComponent;
  let service: jasmine.SpyObj<SwitchService>;

  beforeEach(async () => {
    service = jasmine.createSpyObj('SwitchService', ['simulateAuthorize', 'simulateCapture', 'simulateReversal']);
    service.simulateAuthorize.and.callFake((p: any) =>
      of({ traceId: p.traceId, status: 'CONFIRMED', decision: 'APPROVED', responseCode: '00', connectorId: 'CARDVAULT' }));
    service.simulateCapture.and.returnValue(of({ status: 'CAPTURED', decision: 'APPROVED', responseCode: '00' }));

    await TestBed.configureTestingModule({
      imports: [SimulatorComponent],
      providers: [
        { provide: SwitchService, useValue: service },
        { provide: CardService, useValue: { getCards: () => of([card]) } },
        { provide: CustomerService, useValue: { getCustomers: () => of([]) } },
        { provide: NotificationService, useValue: jasmine.createSpyObj('NotificationService', ['warning', 'error']) },
        {
          provide: CommercialGovernanceService,
          useValue: { load: () => of(null), isCommercial: () => false, canShowDemoSurfaces: () => true, unavailabilityMessage: () => '' }
        }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(SimulatorComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
  });

  function selectOwnCard() {
    component.selectedCardId = card.id;
    component.onCardSelect(card.id);
  }

  function clickButton(text: string) {
    fixture.detectChanges();
    const button = Array.from<HTMLButtonElement>(fixture.nativeElement.querySelectorAll('button'))
      .find(b => b.textContent?.trim() === text);
    expect(button).withContext(`button ${text}`).toBeTruthy();
    button!.click();
    fixture.detectChanges();
  }

  it('sends the vault token, merchant category and country, and no card secrets', () => {
    component.pin = '1234';
    selectOwnCard();
    component.sendSimulation();

    const [payload, key] = service.simulateAuthorize.calls.mostRecent().args as [any, string];
    expect(payload).toEqual(jasmine.objectContaining({ cardToken: 'tok_own_card', bin: 411111, mcc: '5411', countryCode: 'EC' }));
    for (const secret of ['pan', 'tokenPan', 'pinBlock', 'expiryYyMm', 'track2', 'emvTlv']) {
      expect(payload[secret]).withContext(secret).toBeUndefined();
    }
    expect(key).toMatch(UUID);
  });

  it('does not print the vault token in the terminal', () => {
    selectOwnCard();
    component.sendSimulation();
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('#terminalLogArea').textContent).not.toContain('tok_own_card');
  });

  it('captures an approved purchase by its original transaction', () => {
    selectOwnCard();
    component.sendSimulation();
    const [authorize, authorizeKey] = service.simulateAuthorize.calls.mostRecent().args as [any, string];

    clickButton('CAPTURAR');

    const [capture, captureKey] = service.simulateCapture.calls.mostRecent().args as [any, string];
    expect(capture).toEqual(jasmine.objectContaining({ originalTraceId: authorize.traceId, bin: 411111, amount: 10 }));
    expect(capture.traceId).not.toBe(authorize.traceId);
    expect(capture.cardToken).toBeUndefined();
    expect(captureKey).toMatch(UUID);
    expect(captureKey).not.toBe(authorizeKey);
    expect(fixture.nativeElement.textContent).toContain('Captura confirmada');
  });

  it('repeats an uncertain capture with the same key', () => {
    service.simulateCapture.and.returnValue(of({ status: 'PENDING', decision: 'UNKNOWN', responseCode: null }));
    selectOwnCard();
    component.sendSimulation();

    clickButton('CAPTURAR');
    expect(fixture.nativeElement.textContent).toContain('Captura en proceso');
    clickButton('CAPTURAR');

    const [first, second] = service.simulateCapture.calls.allArgs() as [any, string][];
    expect(second).toEqual(first);
  });

  it('repeats a purchase without an answer with the same key and transaction', () => {
    service.simulateAuthorize.and.returnValue(throwError(() => ({ status: 503, message: 'unavailable' })));
    selectOwnCard();
    component.sendSimulation();
    component.sendSimulation();
    component.amount = 20;
    component.sendSimulation();

    const [first, second, changed] = service.simulateAuthorize.calls.allArgs() as [any, string][];
    expect(second).toEqual(first);
    expect(changed[1]).not.toBe(first[1]);
    expect(changed[0].traceId).not.toBe(first[0].traceId);
  });

  it('starts a new purchase after an answer or a rejected request', () => {
    selectOwnCard();
    component.sendSimulation();
    service.simulateAuthorize.and.returnValue(throwError(() => ({ status: 400, message: 'invalid' })));
    component.sendSimulation();
    component.sendSimulation();

    const keys = service.simulateAuthorize.calls.allArgs().map(args => args[1]);
    expect(new Set(keys).size).toBe(3);
  });

  it('keeps the payload of manual entries and offers no capture', () => {
    component.panToken = 'manual-value';
    component.sendSimulation();
    fixture.detectChanges();

    const [payload] = service.simulateAuthorize.calls.mostRecent().args as [any, string];
    expect(payload.pan).toBe('manual-value');
    expect(payload.cardToken).toBeUndefined();
    expect(fixture.nativeElement.textContent).not.toContain('CAPTURAR');
  });

  it('forgets the own card when it switches to ATM', () => {
    selectOwnCard();
    component.onSourceChange('ATM');

    expect(component.selectedCardId).toBe('');
    expect(component.panToken).toBe('');
  });
});
