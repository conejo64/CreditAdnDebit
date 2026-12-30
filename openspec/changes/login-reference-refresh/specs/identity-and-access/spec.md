# Identity and access delta

## ADDED Requirements

### Requirement: Responsive operator login presentation

The operator login SHALL present the existing Zitron authentication flow in a responsive layout with platform context and a clearly identifiable authentication panel. The presentation SHALL preserve the existing credential validation, error handling, password recovery link, and MFA step without introducing public registration or changing session behavior.

#### Scenario: Operator signs in on a desktop or mobile viewport

- GIVEN the operator opens the login page on a supported viewport
- WHEN the page is displayed
- THEN the authentication controls remain visible and usable without horizontal overflow
- AND the existing login and MFA flows retain their behavior
