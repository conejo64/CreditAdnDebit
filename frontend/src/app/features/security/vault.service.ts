import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { environment } from '../../../environments/environment';
import { Observable } from 'rxjs';

export interface VaultKey {
    id: string;
    version: number;
    algorithm: string;
    isActive: boolean;
    createdOn: string;
    expiresOn: string;
}

export interface VaultStats {
    totalTokens: number;
    activeKeyId: string;
    lastRotation: string;
    hsmStatus: 'online' | 'standby' | 'offline';
}

/** Row of CardVault's audit log, as returned by `GET /api/audit/latest`. */
export interface AuditEvent {
    id: string;
    eventType: string;
    occurredOn: string;
    payloadJson: string;
}

@Injectable({
    providedIn: 'root'
})
export class VaultService {
    private http = inject(HttpClient);
    private baseUrl = `${environment.apiUrl}/vault`;

    getActiveKey(): Observable<{ activeKeyId: string; availableKeyIds: string[] }> {
        return this.http.get<{ activeKeyId: string; availableKeyIds: string[] }>(`${this.baseUrl}/active-key`);
    }

    rotateKey(keyId: string): Observable<any> {
        return this.http.post(`${this.baseUrl}/rotate-active-key?keyId=${encodeURIComponent(keyId)}`, {});
    }

    reEncrypt(take: number = 100): Observable<any> {
        return this.http.post(`${this.baseUrl}/reencrypt?take=${take}`, {});
    }

    getVaultAudit(limit: number = 20): Observable<AuditEvent[]> {
        return this.http.get<AuditEvent[]>(`${environment.apiUrl}/audit/latest`, {
            params: { take: limit, eventTypePrefix: 'vault.' }
        });
    }
}
